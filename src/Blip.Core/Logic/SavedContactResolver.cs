using System.Text.Json;
using Blip.Core.Protocol;
using Blip.Core.Transport;

namespace Blip.Core.Logic;

/// <summary>Recover saved DMs for which the bridge's ordinary name lookup was ambiguous.</summary>
internal sealed class SavedContactResolver(IBridgeTransport transport)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    // Null means no matching card. An empty string means saved, with no unambiguous display name.
    private readonly Dictionary<string, string?> _names = new(StringComparer.OrdinalIgnoreCase);
    private string? _fingerprint;
    private DateTimeOffset _retryAfter;

    public static bool NeedsLookup(ChatInfo chat) =>
        string.IsNullOrWhiteSpace(chat.LastName) && string.IsNullOrWhiteSpace(chat.PinName)
        && ChatIds.IsValid(chat.Id) && !ChatIds.IsGroupChat(chat.Id)
        && (ChatIds.IsPhone(chat.Id) ? chat.Id.TrimStart('+').Length >= 5 : chat.Id.Length <= 254);

    public async Task<IReadOnlyList<ChatInfo>> ResolveAsync(IReadOnlyList<ChatInfo> chats, CancellationToken ct)
    {
        var handles = chats.Where(NeedsLookup).Select(c => c.Id).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (handles.Count == 0) return chats;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (DateTimeOffset.UtcNow >= _retryAfter)
            {
                try { await UpdateAsync(handles, ct).ConfigureAwait(false); }
                catch (Exception e) when (e is JsonException or InvalidDataException or (BridgeException and not HostKeyMismatchException))
                {
                    // Older bridges can still supply ordinary names. Avoid probing on every watch event.
                    _retryAfter = DateTimeOffset.UtcNow.AddMinutes(1);
                }
            }
            return chats.Select(c => NeedsLookup(c) && _names.GetValueOrDefault(c.Id) is { } name
                ? c with { SavedContactName = name } : c).ToList();
        }
        finally { _gate.Release(); }
    }

    private async Task UpdateAsync(List<string> handles, CancellationToken ct)
    {
        if (_fingerprint is not null)
        {
            var current = await QueryAsync(new ContactQuery("fingerprint"), ct).ConfigureAwait(false);
            UseFingerprint(current.Fingerprint);
        }
        var missing = handles.Where(h => !_names.ContainsKey(h)).ToArray();
        // The Mac rejects two equivalent keys in one audit and caps its response size.
        var batch = new List<string>();
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var handle in missing)
        {
            string key = handle;
            if (ChatIds.IsPhone(handle))
            {
                var digits = handle.TrimStart('+');
                key = digits.Length > 10 ? digits[^10..] : digits;
            }
            if (batch.Count == 24 || keys.Contains(key))
            {
                await AuditAsync(batch, ct).ConfigureAwait(false);
                batch.Clear();
                keys.Clear();
            }
            batch.Add(handle);
            keys.Add(key);
        }
        if (batch.Count > 0) await AuditAsync(batch, ct).ConfigureAwait(false);
    }

    private async Task AuditAsync(List<string> batch, CancellationToken ct)
    {
        var audit = await QueryAsync(new ContactQuery("audit", batch), ct).ConfigureAwait(false);
        if (audit.HandleCount != batch.Count || audit.SingleCards is null || audit.Duplicates is null || audit.Conflicts is null)
            throw new InvalidDataException("Incomplete contact audit");
        var matches = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var match in audit.SingleCards.Concat(audit.Duplicates).Concat(audit.Conflicts))
        {
            if (match.Handle is null || !batch.Contains(match.Handle, StringComparer.OrdinalIgnoreCase)
                || match.Candidates is not { Count: > 0 } || match.Candidates.Any(c => string.IsNullOrWhiteSpace(c.Name))
                || !matches.TryAdd(match.Handle, DisplayName(match.Candidates))) throw new InvalidDataException("Invalid contact match");
        }
        if (matches.Count + audit.NoMatchCount != batch.Count) throw new InvalidDataException("Incomplete contact matches");
        UseFingerprint(audit.Fingerprint);
        foreach (var handle in batch) _names[handle] = matches.GetValueOrDefault(handle);
    }

    private void UseFingerprint(string? fingerprint)
    {
        if (string.IsNullOrWhiteSpace(fingerprint)) throw new InvalidDataException("Missing contacts fingerprint");
        if (_fingerprint != fingerprint) _names.Clear();
        _fingerprint = fingerprint;
    }

    private async Task<ContactAudit> QueryAsync(ContactQuery query, CancellationToken ct)
    {
        var input = JsonSerializer.SerializeToUtf8Bytes(query, ContactJson.Default.ContactQuery);
        var result = await transport.RunAsync(BridgeTool.Contacts, ["--json", "resolve"], input, ct: ct).ConfigureAwait(false);
        if (!result.Ok) throw new InvalidDataException("Contact lookup unavailable");
        return JsonSerializer.Deserialize(result.Stdout, ContactJson.Default.ContactAudit) is { Ok: true } reply
            ? reply : throw new InvalidDataException("Invalid contact lookup response");
    }

    private static string DisplayName(List<ContactCandidate> candidates)
    {
        var names = candidates.Select(c => c.Name!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (names.Length == 1) return names[0];
        // Require the same full given name and matching remaining words or initials.
        // If two different surnames fit the initial, neither can win.
        return names.FirstOrDefault(full => names.All(other => Expands(full, other))) ?? "";
    }

    private static bool Expands(string fullName, string otherName)
    {
        var full = fullName.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var other = otherName.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (full.Length < 2 || full.Length != other.Length || full[0].TrimEnd('.').Length <= 1
            || !full[0].Equals(other[0], StringComparison.OrdinalIgnoreCase)) return false;
        for (int i = 1; i < full.Length; i++)
        {
            if (full[i].Equals(other[i], StringComparison.OrdinalIgnoreCase)) continue;
            var initial = other[i].TrimEnd('.');
            if (initial.Length != 1 || !char.IsLetter(initial[0]) || full[i].Length <= 1
                || !full[i].StartsWith(initial, StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }
}
