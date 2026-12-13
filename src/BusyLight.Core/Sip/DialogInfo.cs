using System.Xml;
using System.Xml.Linq;
using BusyLight.Core.Pbx;

namespace BusyLight.Core.Sip;

/// <summary>
/// Tracks an extension's calls from BLF notifications: the application/dialog-info+xml documents
/// (RFC 4235) a PBX sends in NOTIFY after a SUBSCRIBE with "Event: dialog". This is the same feed a
/// desk phone's busy-lamp key uses, so it reflects calls on every device, including the mobile app.
/// </summary>
public sealed class DialogInfoTracker
{
    private readonly Dictionary<string, (string State, string Direction)> _dialogs = new();

    /// <summary>Applies one notification body and returns the resulting activity.</summary>
    public CallActivity Apply(string xml)
    {
        if (!string.IsNullOrWhiteSpace(xml))
        {
            XElement root;
            try
            {
                root = XDocument.Parse(xml).Root ?? throw new XmlException("empty document");
            }
            catch (XmlException)
            {
                return Current; // ignore a malformed notification; keep the last good state
            }

            // "full" replaces everything we know; "partial" only updates the dialogs it lists.
            var isPartial = string.Equals((string?)root.Attribute("state"), "partial", StringComparison.OrdinalIgnoreCase);
            if (!isPartial) _dialogs.Clear();

            foreach (var dialog in root.Elements().Where(e => e.Name.LocalName == "dialog"))
            {
                var id = (string?)dialog.Attribute("id") ?? "";
                var state = dialog.Elements().FirstOrDefault(e => e.Name.LocalName == "state")?.Value.Trim().ToLowerInvariant() ?? "";
                var direction = ((string?)dialog.Attribute("direction") ?? "").ToLowerInvariant();
                if (state == "terminated" || state.Length == 0) _dialogs.Remove(id);
                else _dialogs[id] = (state, direction);
            }
        }
        return Current;
    }

    public void Clear() => _dialogs.Clear();

    /// <summary>
    /// confirmed = talking. trying/proceeding/early = not answered yet: ringing if the extension is
    /// the recipient, on-call (dialing out) if it is the initiator.
    /// </summary>
    public CallActivity Current
    {
        get
        {
            var ringing = false;
            foreach (var (state, direction) in _dialogs.Values)
            {
                if (state == "confirmed" || direction == "initiator") return CallActivity.OnCall;
                ringing = true;
            }
            return ringing ? CallActivity.Ringing : CallActivity.None;
        }
    }
}
