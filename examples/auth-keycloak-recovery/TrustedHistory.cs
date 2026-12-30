using System.Text.Json;
using ForgeTrust.AppSurface.Auth.Keycloak;
using static AlpineRecovery.RetentionStore;

namespace AlpineRecovery;

/// <summary>
/// Read-only owner checkpoint from a channel independent of both stores. The owner must durably
/// mark Appending before an acceptance attempt and reconcile it before restoring Stable.
/// </summary>
internal sealed record Checkpoint(string Application, string Profile, string Platform, string Status, string Head)
{
    internal const string FirstUse = "explicit-first-use";

    // RuntimeAcceptance v1 names the journal by this ordered, compact JSON projection.
    internal string Scope() => Hash(JsonSerializer.SerializeToUtf8Bytes(new
    {
        application = Application,
        profile = Profile,
        platform = Platform
    }));

    internal static Checkpoint Load(string file)
    {
        var state = Read<Checkpoint>(file);
        Require(state.Status == "Stable" && (state.Head == FirstUse || Digest(state.Head)));
        return state;
    }

    /// <summary>Use the external head only. Missing or unexpected entries are always conflicts.</summary>
    internal RuntimeAcceptance Open(string root)
    {
        Physical(root);
        Require(Directory.Exists(root));
        return Head == FirstUse
            ? RuntimeAcceptance.FirstUse(root, Application, Profile, Platform)
            : RuntimeAcceptance.Resume(root, Application, Profile, Platform, Head);
    }

    /// <summary>
    /// Check or copy exactly one protected chain from genesis, without following arbitrary filenames.
    /// The pinned last hash binds all preceding receipts. Replay also checks the complete version floors.
    /// </summary>
    internal async Task<int> CheckHistoryAsync(string source, string? destination, CancellationToken token)
    {
        var scope = Scope();
        var directory = PathUtils.PathUnder(source, scope);
        Physical(directory);
        var slots = new List<string>();
        string? previous = null;
        long remaining = ObjectLimit;
        while (previous != (Head == FirstUse ? null : Head))
        {
            token.ThrowIfCancellationRequested();
            Require(slots.Count < 65535);
            var slot = (previous ?? "first") + ".json";
            slots.Add(slot);
            var bytes = Bytes(PathUtils.PathUnder(directory, slot));
            remaining -= bytes.Length;
            Require(remaining >= 0);
            var receipt = Parse(bytes);
            Require(receipt.GetProperty("schemaVersion").GetInt32() == 1
                && receipt.GetProperty("scope").GetString() == scope
                && receipt.GetProperty("platform").GetString() == Platform
                && receipt.GetProperty("previousReceiptDigest").GetString() == previous);
            previous = Hash(bytes);
            if (destination is not null)
            {
                var copy = await CopyAsync(directory, PathUtils.PathUnder(destination, scope), slot, MetadataLimit, token);
                Require(copy.Sha256 == previous && copy.Length == bytes.Length);
            }
        }
        if (Head != FirstUse || Path.Exists(directory))
            ExactNames(directory, slots);
        return slots.Count;
    }
}
