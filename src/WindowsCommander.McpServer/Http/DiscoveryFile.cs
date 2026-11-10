using System.Buffers.Text;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using WindowsCommander.McpServer.Mcp;

namespace WindowsCommander.McpServer.Http;

/// <summary>
/// The discovery record of the shared HTTP instance (<c>http.json</c>). A
/// stdio exe reads it to find the instance it bridges to; launchers and
/// clients read the URL and the bearer token from it.
/// </summary>
public sealed record DiscoveryRecord
{
    public required string Url { get; init; }

    public required int Port { get; init; }

    /// <summary>Process id of the instance; 0 once it stopped cleanly.</summary>
    public required int Pid { get; init; }

    public required string Token { get; init; }

    public required string Version { get; init; }

    public required DateTimeOffset StartedAt { get; init; }

    public required string InstanceId { get; init; }

    /// <summary>False once the instance stopped cleanly. The token stays, so the next start reuses it.</summary>
    public required bool Running { get; init; }

    public DateTimeOffset? StoppedAt { get; init; }
}

public static class DiscoveryFile
{
    /// <summary>Overrides the path of the discovery file (tests use their own, so they never touch a real instance).</summary>
    public const string PathVariable = "WINDOWS_COMMANDER_DISCOVERY_FILE";

    public static string ResolvePath(Func<string, string?> getEnvironmentVariable)
    {
        var overridePath = getEnvironmentVariable(PathVariable);
        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            return Path.GetFullPath(overridePath);
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WindowsCommander",
            "http.json");
    }

    /// <summary>Reads the record; null when the file is missing or unreadable.</summary>
    public static DiscoveryRecord? Read(string path)
    {
        try
        {
            // Share everything: the writer replaces the file while we read it.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<DiscoveryRecord>(stream, JsonOptions.Default);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Writes the record atomically (temp file + replace) with an ACL that
    /// grants the current user only: no inherited entries, so neither other
    /// users nor administrators' groups get read access to the token.
    /// </summary>
    public static void Write(string path, DiscoveryRecord record)
    {
        var directory = Path.GetDirectoryName(path)!;
        if (!Directory.Exists(directory))
        {
            var directorySecurity = new DirectorySecurity();
            directorySecurity.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            directorySecurity.AddAccessRule(new FileSystemAccessRule(
                CurrentUser,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            new DirectoryInfo(directory).Create(directorySecurity);
        }

        var temp = Path.Combine(directory, $".{Path.GetFileName(path)}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(record, new JsonSerializerOptions(JsonOptions.Default) { WriteIndented = true });
        using (var stream = new FileInfo(temp).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None, 4096, FileOptions.None, CurrentUserOnly()))
        {
            stream.Write(bytes);
        }

        // A reader may hold the file for a moment; retry the replace briefly.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(temp, path, overwrite: true);
                return;
            }
            catch (IOException) when (attempt < 20)
            {
                Thread.Sleep(25);
            }
            catch
            {
                TryDelete(temp);
                throw;
            }
        }
    }

    /// <summary>
    /// Invalidates the record on clean shutdown: running=false, pid=0. The
    /// token is kept so clients configured with it keep working after the
    /// next start. Only the instance that wrote the record may do this; a
    /// newer instance's record is left alone.
    /// </summary>
    public static bool MarkStopped(string path, string instanceId)
    {
        var record = Read(path);
        if (record is null || record.InstanceId != instanceId || !record.Running)
        {
            return false;
        }

        Write(path, record with { Running = false, Pid = 0, StoppedAt = DateTimeOffset.UtcNow });
        return true;
    }

    /// <summary>
    /// True when the record names a running instance: marked running, a
    /// usable token, and its pid alive and started no later than the record
    /// says (a pid that a newer process reuses is stale).
    /// </summary>
    public static bool IsLive(DiscoveryRecord record, Func<int, DateTimeOffset?> processStartTime)
    {
        if (!record.Running || record.Pid <= 0 || record.Port is <= 0 or > 65535 || !IsUsableToken(record.Token))
        {
            return false;
        }

        var started = processStartTime(record.Pid);
        return started is not null && started.Value <= record.StartedAt.AddSeconds(2);
    }

    /// <summary>
    /// Start time of a running process; null when it is gone. A process we
    /// may not inspect (elevated) counts as alive with an unknown start time.
    /// </summary>
    public static DateTimeOffset? GetProcessStartTime(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.HasExited)
            {
                return null;
            }

            return new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero);
        }
        catch (ArgumentException)
        {
            return null;
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            return DateTimeOffset.MinValue;
        }
    }

    /// <summary>A new bearer token: 256 random bits, base64url (43 characters).</summary>
    public static string NewToken()
    {
        return Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
    }

    public static bool IsUsableToken(string? token)
    {
        return token is { Length: >= 32 and <= 512 }
            && token.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    }

    private static SecurityIdentifier CurrentUser => WindowsIdentity.GetCurrent().User
        ?? throw new InvalidOperationException("The current user has no SID.");

    private static FileSecurity CurrentUserOnly()
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(CurrentUser, FileSystemRights.FullControl, AccessControlType.Allow));
        return security;
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}
