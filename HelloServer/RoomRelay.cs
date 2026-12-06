using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace HelloServer;

// Room routing policy. Socket lifetime and game payload types belong to adapters.
public sealed class RoomRelay
{
    private sealed class MemberInput
    {
        public string Latest;
    }

    private readonly ConcurrentDictionary<string, MemberInput> members = new();
    private readonly object membershipGate = new();
    private string hostId;
    private bool expired;

    public string HostId => Volatile.Read(ref hostId);
    public bool IsExpired => Volatile.Read(ref expired);

    public bool AddMember(string id)
    {
        lock (membershipGate)
        {
            if (expired) throw new InvalidOperationException("Room has expired.");
            bool isHost = members.IsEmpty;
            if (!members.TryAdd(id, new MemberInput()))
                throw new ArgumentException("Member ID is already registered.", nameof(id));
            if (isHost) Volatile.Write(ref hostId, id);
            return isHost;
        }
    }

    public bool RemoveMember(string id)
    {
        lock (membershipGate)
        {
            if (!members.TryRemove(id, out _)) return false;
            bool wasHost = id == hostId;
            if (wasHost)
            {
                Volatile.Write(ref expired, true);
                Volatile.Write(ref hostId, null);
            }
            return wasHost;
        }
    }

    public bool StoreGuestInput(string id, string json)
    {
        string host = HostId;
        if (IsExpired || host == null || id == host || !members.TryGetValue(id, out MemberInput member))
            return false;

        Interlocked.Exchange(ref member.Latest, ReplaceId(json, id));
        return true;
    }

    // Guest event goes to the host as is, with Id stamped by the server. Null means drop it.
    public string StampGuestEvent(string id, string json)
    {
        string host = HostId;
        if (IsExpired || host == null || id == host || !members.ContainsKey(id))
            return null;
        return ReplaceId(json, id);
    }

    // Keeps every field except a top-level Id, then writes the sender's real Id.
    private static string ReplaceId(string json, string id)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        using MemoryStream stream = new();
        using (Utf8JsonWriter writer = new(stream))
        {
            writer.WriteStartObject();
            foreach (JsonProperty property in document.RootElement.EnumerateObject())
            {
                if (property.Name != "Id") property.WriteTo(writer);
            }
            writer.WriteString("Id", id);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    // Exchange preserves the existing latest-input-per-member tick semantics.
    public string DrainGuestInputs()
    {
        if (IsExpired || HostId == null) return null;
        List<string> inputs = new();
        foreach (MemberInput member in members.Values)
        {
            string input = Interlocked.Exchange(ref member.Latest, null);
            if (input != null) inputs.Add(input);
        }
        if (inputs.Count == 0) return null;

        using MemoryStream stream = new();
        using (Utf8JsonWriter writer = new(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("Type", "inputGroup");
            writer.WriteStartArray("Inputs");
            foreach (string input in inputs) writer.WriteRawValue(input);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    public string[] SnapshotRecipients(string senderId)
    {
        if (IsExpired || senderId != HostId) return Array.Empty<string>();
        return members.Keys.Where(id => id != senderId).ToArray();
    }
}
