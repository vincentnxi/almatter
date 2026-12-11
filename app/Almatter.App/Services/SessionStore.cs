using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Almatter.App.Models;

namespace Almatter.App.Services;

/// <summary>
/// Remembers the logged-in session across restarts, so the app doesn't ask
/// for a password every time it's relaunched. On Windows, encrypted with
/// DPAPI (ProtectedData, scoped to the current Windows user account) —
/// only this Windows user, on this machine, can ever decrypt the file. On
/// Linux, kept in the desktop's keyring (<see cref="LinuxSecretStore"/>);
/// with no keyring the session is simply not remembered, never written to
/// disk in clear.
/// Stores the session token, never the password itself: the password is
/// only ever used once, for the login call that produces this token.
/// </summary>
internal static class SessionStore
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Almatter",
        "session.dat");

    // DPAPI's optional "entropy" — an extra ingredient mixed into the
    // encryption. Not a secret in itself (DPAPI's real security comes from
    // the Windows user's own protected key); it just keeps this file from
    // being decryptable by unrelated code that also happens to call DPAPI
    // under the same Windows account.
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Almatter.SessionStore.v1");

    public static void Save(Session session)
    {
        if (OperatingSystem.IsLinux())
        {
            try
            {
                // Wiped by the store once written.
                LinuxSecretStore.StoreInBackground(JsonSerializer.SerializeToUtf8Bytes(session, StorageJsonContext.Default.Session));
            }
            catch
            {
                // Not being able to remember the session just means a normal login next time.
            }
            return;
        }

        // DPAPI exists on Windows only. Until macOS gets its own secure
        // storage (see docs/PLATFORM_PORTABILITY.md) the session is not
        // remembered there, rather than written to disk unencrypted.
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            var dir = Path.GetDirectoryName(FilePath);
            if (dir is not null)
            {
                Directory.CreateDirectory(dir);
            }
            var json = JsonSerializer.SerializeToUtf8Bytes(session, StorageJsonContext.Default.Session);
            var encrypted = ProtectedData.Protect(json, Entropy, DataProtectionScope.CurrentUser);
            AtomicFile.WriteAllBytes(FilePath, encrypted);
        }
        catch
        {
            // Not being able to remember the session just means a normal login next time.
        }
    }

    public static Session? Load()
    {
        if (OperatingSystem.IsLinux())
        {
            if (LinuxSecretStore.Load() is not { } secret)
            {
                return null;
            }
            try
            {
                return JsonSerializer.Deserialize(secret, StorageJsonContext.Default.Session);
            }
            catch (JsonException)
            {
                return null;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(secret);
            }
        }

        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            var encrypted = File.ReadAllBytes(FilePath);
            var json = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
            return JsonSerializer.Deserialize(json, StorageJsonContext.Default.Session);
        }
        catch
        {
            // Missing file, corrupt data, a DPAPI key no longer valid (e.g.
            // restored from a different machine/profile) — just means no
            // remembered session, not a crash.
            return null;
        }
    }

    public static void Clear()
    {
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
