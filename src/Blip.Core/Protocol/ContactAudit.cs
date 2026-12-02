using System.Text.Json.Serialization;

namespace Blip.Core.Protocol;

internal sealed record ContactQuery(string Operation, List<string>? Handles = null);
internal sealed record ContactAudit(bool Ok, string? Fingerprint, int? HandleCount, int? NoMatchCount,
    List<ContactMatch>? SingleCards, List<ContactMatch>? Duplicates, List<ContactMatch>? Conflicts);
internal sealed record ContactMatch(string? Handle, List<ContactCandidate>? Candidates);
internal sealed record ContactCandidate(string? Name);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ContactQuery))]
[JsonSerializable(typeof(ContactAudit))]
internal partial class ContactJson : JsonSerializerContext;
