using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Almatter.App.Models;

namespace Almatter.App.Services;

/// <summary>
/// Remembers the saved servers and their sessions across restarts, so the
/// app doesn't ask for a password every time it's relaunched. On Windows,
/// encrypted with DPAPI (ProtectedData, scoped to the current Windows user
/// account) — only this Windows user, on this machine, can ever decrypt the
/// file. On Linux, kept in the desktop's keyring (<see cref="LinuxSecretStore"/>);
/// with no keyring the sessions are simply not remembered, never written to
/// disk in clear.
/// Stores session tokens, never a password: a password is only ever used
/// once, for the login call that produces its token.
///
/// All the servers go in one encrypted record. Before several servers could
/// be saved it held a single <see cref="Session"/>; such a record is read as
/// one saved server, given an account id, and written back in the new shape.
/// Only the UI thread calls this class.
/// </summary>
internal static class SessionStore
{
    private static readonly string FilePath = Path.Combine(
        AppFolders.Local,
        "session.dat");

    // DPAPI's optional "entropy" — an extra ingredient mixed into the
    // encryption. Not a secret in itself (DPAPI's real security comes from
    // the Windows user's own protected key); it just keeps this file from
    // being decryptable by unrelated code that also happens to call DPAPI
    // under the same Windows account.
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Almatter.SessionStore.v1");

    /// <summary>
    /// What was last read or written. The Linux keyring is written in the
    /// background, so reading it back right after a change could still give
    /// the previous version: every read after the first comes from here.
    /// </summary>
    private static SavedSessions? _current;

    /// <summary>A new account id: 16 random lowercase hex digits, the shape the core accepts as a folder name.</summary>
    public static string NewAccountId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));

    /// <summary>Every saved server, and which one is shown. Never null; empty when nothing is saved.</summary>
    public static SavedSessions LoadAll()
    {
        if (_current is null)
        {
            _current = Read() ?? new SavedSessions();
            // A record from before several servers could be saved, or one
            // whose active server is gone: settled once, and written back.
            if (_current.Servers.Count > 0 && !_current.Servers.Any(s => s.AccountId == _current.ActiveAccountId))
            {
                _current.ActiveAccountId = _current.Servers[0].AccountId;
                Write(_current);
            }
        }
        return Copy(_current);
    }

    /// <summary>The server the window shows, or null when nothing is saved.</summary>
    public static Session? LoadActive()
    {
        var all = LoadAll();
        return all.Servers.FirstOrDefault(s => s.AccountId == all.ActiveAccountId);
    }

    /// <summary>Adds a server, or replaces the saved session with the same account id.</summary>
    public static void Save(Session session, bool makeActive)
    {
        if (session.AccountId.Length == 0)
        {
            throw new ArgumentException("A saved session needs an account id.", nameof(session));
        }
        var all = LoadAll();
        var index = all.Servers.FindIndex(s => s.AccountId == session.AccountId);
        if (index >= 0)
        {
            // The team's name is only ever changed by RememberTeamName: a
            // session kept elsewhere since it was saved has an older one.
            all.Servers[index] = session with { TeamName = all.Servers[index].TeamName };
        }
        else
        {
            all.Servers.Add(session);
        }
        if (makeActive || all.ActiveAccountId.Length == 0)
        {
            all.ActiveAccountId = session.AccountId;
        }
        Replace(all);
    }

    /// <summary>Makes another saved server the one the window shows.</summary>
    public static void SetActive(string accountId)
    {
        var all = LoadAll();
        if (all.ActiveAccountId == accountId || !all.Servers.Any(s => s.AccountId == accountId))
        {
            return;
        }
        all.ActiveAccountId = accountId;
        Replace(all);
    }

    /// <summary>Forgets a saved server's session. The next one becomes active if it was.</summary>
    public static void Remove(string accountId)
    {
        var all = LoadAll();
        if (all.Servers.RemoveAll(s => s.AccountId == accountId) == 0)
        {
            return;
        }
        if (all.ActiveAccountId == accountId)
        {
            all.ActiveAccountId = all.Servers.FirstOrDefault()?.AccountId ?? "";
        }
        Replace(all);
    }

    /// <summary>Records the team's name for a saved server's entry in the server list.</summary>
    public static void RememberTeamName(string accountId, string teamName)
    {
        var all = LoadAll();
        var index = all.Servers.FindIndex(s => s.AccountId == accountId);
        if (index < 0 || teamName.Length == 0 || all.Servers[index].TeamName == teamName)
        {
            return;
        }
        all.Servers[index] = all.Servers[index] with { TeamName = teamName };
        Replace(all);
    }

    private static void Replace(SavedSessions all)
    {
        _current = Copy(all);
        if (all.Servers.Count == 0)
        {
            Clear();
            return;
        }
        Write(_current);
    }

    private static SavedSessions Copy(SavedSessions all) =>
        new() { Servers = [.. all.Servers], ActiveAccountId = all.ActiveAccountId };

    /// <summary>
    /// Reads the record in either shape. A single session (from before
    /// several servers could be saved) becomes the one saved server, under a
    /// new account id: the core gives that account the cache it already has.
    /// </summary>
    private static SavedSessions? Read()
    {
        if (ReadBytes() is not { } json)
        {
            return null;
        }
        try
        {
            var all = JsonSerializer.Deserialize(json, StorageJsonContext.Default.SavedSessions);
            if (all is { Servers.Count: > 0 })
            {
                // Entries without an id cannot be routed to the core; they
                // would only come from a hand-edited record.
                all.Servers.RemoveAll(s => s.AccountId.Length == 0);
                return all;
            }
            if (JsonSerializer.Deserialize(json, StorageJsonContext.Default.Session) is { BaseUrl.Length: > 0, Token.Length: > 0, User: not null } single)
            {
                var migrated = single with { AccountId = NewAccountId() };
                var saved = new SavedSessions { Servers = [migrated], ActiveAccountId = migrated.AccountId };
                // Written back at once: read again in the old shape, it would
                // get another id, and another (empty) cache with it.
                Write(saved);
                return saved;
            }
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(json);
        }
    }

    private static byte[]? ReadBytes()
    {
        if (OperatingSystem.IsLinux())
        {
            return LinuxSecretStore.Load();
        }

        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            var encrypted = File.ReadAllBytes(FilePath);
            return ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
        }
        catch
        {
            // Missing file, corrupt data, a DPAPI key no longer valid (e.g.
            // restored from a different machine/profile) — just means no
            // remembered session, not a crash.
            return null;
        }
    }

    private static void Write(SavedSessions all)
    {
        if (OperatingSystem.IsLinux())
        {
            try
            {
                // Wiped by the store once written.
                LinuxSecretStore.StoreInBackground(JsonSerializer.SerializeToUtf8Bytes(all, StorageJsonContext.Default.SavedSessions));
            }
            catch
            {
                // Not being able to remember the sessions just means a normal login next time.
            }
            return;
        }

        // DPAPI exists on Windows only. Until macOS gets its own secure
        // storage (see docs/PLATFORM_PORTABILITY.md) the sessions are not
        // remembered there, rather than written to disk unencrypted.
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        byte[]? json = null;
        try
        {
            var dir = Path.GetDirectoryName(FilePath);
            if (dir is not null)
            {
                Directory.CreateDirectory(dir);
            }
            json = JsonSerializer.SerializeToUtf8Bytes(all, StorageJsonContext.Default.SavedSessions);
            var encrypted = ProtectedData.Protect(json, Entropy, DataProtectionScope.CurrentUser);
            AtomicFile.WriteAllBytes(FilePath, encrypted);
        }
        catch
        {
            // Not being able to remember the sessions just means a normal login next time.
        }
        finally
        {
            if (json is not null)
            {
                CryptographicOperations.ZeroMemory(json);
            }
        }
    }

    /// <summary>Forgets every saved server.</summary>
    public static void Clear()
    {
        _current = new SavedSessions();
        if (OperatingSystem.IsLinux())
        {
            LinuxSecretStore.Delete();
            return;
        }

        try
        {
            File.Delete(FilePath);
        }
        catch
        {
            // Best-effort — a leftover file just gets overwritten by the next Save.
        }
    }
}
