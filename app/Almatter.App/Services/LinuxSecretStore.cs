using System;
using System.Collections.Generic;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Tmds.DBus.Protocol;

namespace Almatter.App.Services;

/// <summary>
/// Keeps one secret in the desktop's keyring through the freedesktop Secret
/// Service (GNOME Keyring, KWallet, KeePassXC…), spoken to over D-Bus — the
/// Linux counterpart of DPAPI for <see cref="SessionStore"/>. The keyring is
/// encrypted on disk with the user's login password and unlocked with their
/// session, so the secret is never written anywhere in clear.
///
/// The transfer uses the Secret Service "plain" algorithm: the secret crosses
/// the user's own session bus unencrypted. That bus is reachable only by
/// processes of the same user, which could just as well ask the keyring for
/// the item themselves, so the encrypted variant would add nothing here.
///
/// Uses Tmds.DBus.Protocol, which Avalonia already ships for its own Linux
/// desktop integration: no new library in the app.
///
/// Every call is synchronous for its callers but runs on the thread pool
/// with a ceiling, so a missing or stuck keyring cannot freeze the app: the
/// answer is then simply "nothing stored", as on a desktop with no keyring.
/// </summary>
[SupportedOSPlatform("linux")]
internal static class LinuxSecretStore
{
    private const string Bus = "org.freedesktop.secrets";
    private const string ServicePath = "/org/freedesktop/secrets";
    private const string ServiceInterface = "org.freedesktop.Secret.Service";
    private const string CollectionInterface = "org.freedesktop.Secret.Collection";
    private const string ItemInterface = "org.freedesktop.Secret.Item";
    private const string PromptInterface = "org.freedesktop.Secret.Prompt";
    private const string NoObject = "/";

    /// <summary>
    /// Long enough for the user to type their password into the keyring's
    /// own unlock dialog, which can appear when the keyring is locked (an
    /// automatic login does not unlock it).
    /// </summary>
    private static readonly TimeSpan Ceiling = TimeSpan.FromMinutes(2);

    /// <summary>What marks Almatter's item among the keyring's others, and what "seahorse" (Passwords and Keys) shows.</summary>
    private static readonly Dictionary<string, string> Attributes = new()
    {
        ["application"] = "io.github.vincentnxi.Almatter",
        ["kind"] = "session",
    };

    private const string Label = "Almatter — session";

    /// <summary>Stores and deletes run one after the other, in the order they were asked for.</summary>
    private static readonly object Order = new();
    private static Task _pending = Task.CompletedTask;

    /// <summary>
    /// Stores the secret without holding up the caller — the UI thread, right
    /// after a login: the keyring may first show its unlock dialog, and the
    /// main window must not wait for it. Takes ownership of
    /// <paramref name="secret"/> and wipes it once stored.
    /// </summary>
    public static void StoreInBackground(byte[] secret)
    {
        lock (Order)
        {
            _pending = _pending.ContinueWith(_ =>
            {
                try
                {
                    Store(secret);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(secret);
                }
            }, TaskScheduler.Default);
        }
    }

    private static bool Store(byte[] secret) =>
        Run(async connection =>
        {
            var session = await OpenSessionAsync(connection);
            var collection = await ReadAliasAsync(connection, "default");
            if (collection == NoObject || !await UnlockAsync(connection, collection))
            {
                return false;
            }
            var prompt = await CreateItemAsync(connection, collection, session, secret);
            return prompt == NoObject || await PromptAsync(connection, prompt);
        });

    public static byte[]? Load() =>
        Run(async connection =>
        {
            var (unlocked, locked) = await SearchItemsAsync(connection);
            if (unlocked.Length == 0 && locked.Length > 0 && await UnlockAsync(connection, locked[0]))
            {
                unlocked = [locked[0]];
            }
            if (unlocked.Length == 0)
            {
                return null;
            }
            var session = await OpenSessionAsync(connection);
            return await GetSecretAsync(connection, unlocked[0], session);
        });

    /// <summary>
    /// Deletes the stored secret. Synchronous on purpose: at logout the app
    /// may exit right after, and the token must be gone by then. Waits first
    /// for a store still in progress, which would otherwise write it back.
    /// </summary>
    public static void Delete()
    {
        Task before;
        lock (Order)
        {
            before = _pending;
        }
        before.Wait(Ceiling);
        DeleteNow();
    }

    private static bool DeleteNow() =>
        Run(async connection =>
        {
            var (unlocked, locked) = await SearchItemsAsync(connection);
            foreach (var item in unlocked)
            {
                var prompt = await DeleteItemAsync(connection, item);
                if (prompt != NoObject)
                {
                    await PromptAsync(connection, prompt);
                }
            }
            // A locked item is left alone rather than asking for the keyring
            // password at logout; the next Store replaces it anyway.
            return locked.Length == 0;
        });

    private static T? Run<T>(Func<DBusConnection, Task<T>> work)
    {
        if (DBusAddress.Session is not { } address)
        {
            return default;
        }
        var task = Task.Run(async () =>
        {
            using var connection = new DBusConnection(address);
            await connection.ConnectAsync();
            return await work(connection);
        });
        try
        {
            return task.Wait(Ceiling) ? task.Result : default;
        }
        catch (AggregateException)
        {
            // No keyring service, a refused prompt, a D-Bus error: nothing stored.
            return default;
        }
    }

    // Each call is built by its own *Message method and sent afterwards. The
    // writer must be disposed before the message goes out: disposing it while
    // the send was still in flight (a "using" in the method that also called
    // CallMethodAsync) let the bus receive damaged bytes, and it disconnected
    // the app for "a message with an invalid body".

    private static Task<string> OpenSessionAsync(DBusConnection connection) =>
        connection.CallMethodAsync(OpenSessionMessage(connection), static (Message message, object? _) =>
        {
            var reader = message.GetBodyReader();
            reader.ReadVariantValue();
            return reader.ReadObjectPathAsString();
        }, null);

    private static MessageBuffer OpenSessionMessage(DBusConnection connection)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Bus, ServicePath, ServiceInterface, "OpenSession", "sv", MessageFlags.None);
        writer.WriteString("plain");
        writer.WriteVariantString("");
        return writer.CreateMessage();
    }

    private static Task<string> ReadAliasAsync(DBusConnection connection, string alias) =>
        connection.CallMethodAsync(ReadAliasMessage(connection, alias), static (Message message, object? _) =>
            message.GetBodyReader().ReadObjectPathAsString(), null);

    private static MessageBuffer ReadAliasMessage(DBusConnection connection, string alias)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Bus, ServicePath, ServiceInterface, "ReadAlias", "s", MessageFlags.None);
        writer.WriteString(alias);
        return writer.CreateMessage();
    }

    private static Task<(string[] Unlocked, string[] Locked)> SearchItemsAsync(DBusConnection connection) =>
        connection.CallMethodAsync(SearchItemsMessage(connection), static (Message message, object? _) =>
        {
            var reader = message.GetBodyReader();
            var unlocked = ToStrings(reader.ReadArrayOfObjectPath());
            var locked = ToStrings(reader.ReadArrayOfObjectPath());
            return (unlocked, locked);
        }, null);

    private static MessageBuffer SearchItemsMessage(DBusConnection connection)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Bus, ServicePath, ServiceInterface, "SearchItems", "a{ss}", MessageFlags.None);
        var dictionary = writer.WriteDictionaryStart();
        foreach (var (key, value) in Attributes)
        {
            writer.WriteDictionaryEntryStart();
            writer.WriteString(key);
            writer.WriteString(value);
        }
        writer.WriteDictionaryEnd(dictionary);
        return writer.CreateMessage();
    }

    /// <summary>Unlocks a collection or an item, through the keyring's own password dialog if it needs one. False when the user dismissed it.</summary>
    private static async Task<bool> UnlockAsync(DBusConnection connection, string target)
    {
        var (unlocked, prompt) = await connection.CallMethodAsync(UnlockMessage(connection, target), static (Message message, object? _) =>
        {
            var reader = message.GetBodyReader();
            var done = reader.ReadArrayOfObjectPath();
            return (done.Length, reader.ReadObjectPathAsString());
        }, null);
        return unlocked > 0 || (prompt != NoObject && await PromptAsync(connection, prompt));
    }

    private static MessageBuffer UnlockMessage(DBusConnection connection, string target)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Bus, ServicePath, ServiceInterface, "Unlock", "ao", MessageFlags.None);
        writer.WriteArray(new ObjectPath[] { new(target) });
        return writer.CreateMessage();
    }

    private static Task<string> CreateItemAsync(DBusConnection connection, string collection, string session, byte[] secret) =>
        connection.CallMethodAsync(CreateItemMessage(connection, collection, session, secret), static (Message message, object? _) =>
        {
            var reader = message.GetBodyReader();
            reader.ReadObjectPath();
            return reader.ReadObjectPathAsString();
        }, null);

    private static MessageBuffer CreateItemMessage(DBusConnection connection, string collection, string session, byte[] secret)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Bus, collection, CollectionInterface, "CreateItem", "a{sv}(oayays)b", MessageFlags.None);
        writer.WriteDictionary(new Dictionary<string, VariantValue>
        {
            ["org.freedesktop.Secret.Item.Label"] = VariantValue.String(Label),
            ["org.freedesktop.Secret.Item.Attributes"] = new Dict<string, string>(Attributes).AsVariantValue(),
        });
        writer.WriteStructureStart();
        writer.WriteObjectPath(session);
        writer.WriteArray(Array.Empty<byte>());
        writer.WriteArray(secret);
        writer.WriteString("application/json");
        writer.WriteBool(true); // replace the item that has the same attributes
        return writer.CreateMessage();
    }

    private static Task<byte[]> GetSecretAsync(DBusConnection connection, string item, string session) =>
        connection.CallMethodAsync(GetSecretMessage(connection, item, session), static (Message message, object? _) =>
        {
            var reader = message.GetBodyReader();
            reader.AlignStruct();
            reader.ReadObjectPath();
            var parameters = reader.ReadArrayOfByte();
            CryptographicOperations.ZeroMemory(parameters);
            return reader.ReadArrayOfByte();
        }, null);

    private static MessageBuffer GetSecretMessage(DBusConnection connection, string item, string session)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Bus, item, ItemInterface, "GetSecret", "o", MessageFlags.None);
        writer.WriteObjectPath(session);
        return writer.CreateMessage();
    }

    private static Task<string> DeleteItemAsync(DBusConnection connection, string item) =>
        connection.CallMethodAsync(DeleteItemMessage(connection, item), static (Message message, object? _) =>
            message.GetBodyReader().ReadObjectPathAsString(), null);

    private static MessageBuffer DeleteItemMessage(DBusConnection connection, string item)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Bus, item, ItemInterface, "Delete", null, MessageFlags.None);
        return writer.CreateMessage();
    }

    /// <summary>
    /// Shows a dialog the keyring asked for (its unlock password, say) and
    /// waits for the answer: true when the user went through with it.
    /// </summary>
    private static async Task<bool> PromptAsync(DBusConnection connection, string prompt)
    {
        var completed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        // No sender in the rule: the keyring answers from its unique bus name
        // (":1.7"), not "org.freedesktop.secrets". The prompt's own object
        // path is specific enough.
        using var watch = await connection.WatchSignalAsync(
            null, prompt, PromptInterface, "Completed",
            static (Message message, object? _) => message.GetBodyReader().ReadBool(),
            (Notification<bool> notification) =>
            {
                // Value first. Notification.Exception throws on anything but a
                // completion, and a handler that throws stops this connection
                // from dispatching anything after it: the keyring's answer was
                // then never seen and the wait ran to the ceiling.
                if (notification.HasValue)
                {
                    completed.TrySetResult(!notification.Value); // the signal says "dismissed"
                }
                else if (notification.IsCompletion)
                {
                    if (notification.Exception is { } error)
                    {
                        completed.TrySetException(error);
                    }
                    else
                    {
                        completed.TrySetResult(false);
                    }
                }
            },
            ObserverFlags.None, emitOnCapturedContext: false);

        await connection.CallMethodAsync(PromptMessage(connection, prompt));
        return await completed.Task;
    }

    private static MessageBuffer PromptMessage(DBusConnection connection, string prompt)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Bus, prompt, PromptInterface, "Prompt", "s", MessageFlags.None);
        writer.WriteString(""); // no parent window id: the dialog stands on its own
        return writer.CreateMessage();
    }

    private static string[] ToStrings(ObjectPath[] paths) => Array.ConvertAll(paths, static path => path.ToString());
}
