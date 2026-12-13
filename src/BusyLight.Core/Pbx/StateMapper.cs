using System.Text.Json;
using BusyLight.Core.Config;

namespace BusyLight.Core.Pbx;

/// <summary>Pure functions that turn 3CX API payloads into a call activity and a light state.</summary>
public static class StateMapper
{
    // Statuses that mean "not answered yet". Anything else on a matching call counts as on-call,
    // because for a busy light it is safer to show red than to miss a call in an unexpected state.
    private static readonly string[] PreAnswerStatuses = { "Routing", "Ringing", "Dialing", "Initiating" };

    /// <summary>Final light state. A live call always wins over the status profile.</summary>
    public static LightState Map(CallActivity activity, string? profileName, IReadOnlyList<string> availableProfiles)
    {
        if (activity == CallActivity.OnCall) return LightState.OnCall;
        if (activity == CallActivity.Ringing) return LightState.Ringing;
        if (string.IsNullOrWhiteSpace(profileName)) return LightState.Available;
        return availableProfiles.Any(p => p.Equals(profileName.Trim(), StringComparison.OrdinalIgnoreCase))
            ? LightState.Available
            : LightState.Away;
    }

    /// <summary>
    /// Call Control API: body of GET /callcontrol/{dn}/participants (a JSON array).
    /// Each participant is one leg on the extension, whatever device it is on (desk phone, web client, mobile app).
    /// </summary>
    public static CallActivity FromCallControlParticipants(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return CallActivity.None;

        var ringing = false;
        foreach (var participant in doc.RootElement.EnumerateArray())
        {
            var status = participant.TryGetProperty("status", out var s) ? s.GetString() ?? "" : "";
            if (status.Equals("Ringing", StringComparison.OrdinalIgnoreCase)) ringing = true;
            else return CallActivity.OnCall; // Connected, Dialing, or anything unexpected
        }
        return ringing ? CallActivity.Ringing : CallActivity.None;
    }

    /// <summary>
    /// XAPI: body of GET /xapi/v1/ActiveCalls. Caller and Callee are display strings that begin with
    /// the DN number, e.g. "105 Jane Doe" or "10000 Main Trunk (+14175551234)".
    /// </summary>
    public static CallActivity FromActiveCalls(string json, string extension)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("value", out var calls) || calls.ValueKind != JsonValueKind.Array)
            return CallActivity.None;

        var ringing = false;
        foreach (var call in calls.EnumerateArray())
        {
            var isCaller = LeadingNumber(GetString(call, "Caller")) == extension;
            var isCallee = LeadingNumber(GetString(call, "Callee")) == extension;
            if (!isCaller && !isCallee) continue;

            var status = GetString(call, "Status");
            var preAnswer = PreAnswerStatuses.Any(p => p.Equals(status, StringComparison.OrdinalIgnoreCase));
            if (preAnswer && isCallee && !isCaller) ringing = true;
            else return CallActivity.OnCall; // talking, or this extension is the one dialing
        }
        return ringing ? CallActivity.Ringing : CallActivity.None;
    }

    /// <summary>XAPI: body of GET /xapi/v1/Users?$filter=Number eq 'N'. Returns null when the extension is not found.</summary>
    public static UserPresence? FromUsers(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("value", out var users) || users.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var user in users.EnumerateArray())
        {
            var name = $"{GetString(user, "FirstName")} {GetString(user, "LastName")}".Trim();
            return new UserPresence(GetString(user, "Number"), name, GetString(user, "CurrentProfileName"));
        }
        return null;
    }

    internal static string LeadingNumber(string text)
    {
        text = text.TrimStart();
        var length = 0;
        while (length < text.Length && char.IsAsciiDigit(text[length])) length++;
        return text[..length];
    }

    private static string GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";
}

public sealed record UserPresence(string Number, string DisplayName, string ProfileName);
