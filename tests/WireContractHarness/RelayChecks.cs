using System.Text.Json.Nodes;
using HelloServer;

static class RelayChecks
{
    public static async Task<int> RunAsync(Action<bool, string> check)
    {
        RoomRelay relay = new();
        check(relay.AddMember("host") && !relay.AddMember("guest"), "first member owns host role");
        check(!relay.StoreGuestInput("host", "{}") && !relay.StoreGuestInput("stranger", "{}"),
            "host and unregistered inputs are rejected");
        check(relay.StampGuestEvent("host", "{}") == null && relay.StampGuestEvent("stranger", "{}") == null &&
              JsonNode.Parse(relay.StampGuestEvent("guest", """{"Type":"guestEvent","Id":"forged"}"""))["Id"]!.GetValue<string>() == "guest",
            "host and unregistered guest events are rejected; guest event Id is stamped");
        check(relay.SnapshotRecipients("guest").Length == 0 &&
              relay.SnapshotRecipients("host").SequenceEqual(new[] { "guest" }), "only host routes snapshots");
        Console.WriteLine("PASS relay host/guest authority and snapshot recipients");

        const string payload = """{"Type":"input","Id":"forged","Future":{"Id":"nested-id","Huge":12345678901234567890,"Flags":[true,null,"new"]},"Sequence":1}""";
        relay.StoreGuestInput("guest", payload);
        JsonNode latest = JsonNode.Parse(payload);
        latest["Sequence"] = 2;
        relay.StoreGuestInput("guest", latest.ToJsonString());
        JsonNode group = JsonNode.Parse(relay.DrainGuestInputs());
        latest["Id"] = "guest";
        check(group["Type"].GetValue<string>() == "inputGroup" &&
              group["Inputs"].AsArray().Count == 1 && JsonNode.DeepEquals(group["Inputs"][0], latest) &&
              relay.DrainGuestInputs() == null, "latest input preserves unknown payload and rewrites only top-level ID");
        Console.WriteLine("PASS relay latest input, unknown nested fields and single drain");

        RoomRelay otherRoom = new();
        otherRoom.AddMember("other-host");
        otherRoom.AddMember("other-guest");
        relay.StoreGuestInput("guest", payload);
        check(otherRoom.DrainGuestInputs() == null && otherRoom.SnapshotRecipients("host").Length == 0 &&
              relay.SnapshotRecipients("other-host").Length == 0, "room state is isolated");
        relay.DrainGuestInputs();
        Console.WriteLine("PASS relay room isolation");

        List<int> received = new();
        using Barrier start = new(2);
        Task writer = Task.Run(() =>
        {
            start.SignalAndWait();
            for (int i = 1; i <= 1000; i++)
                relay.StoreGuestInput("guest", $"{{\"Type\":\"input\",\"Sequence\":{i}}}");
        });
        start.SignalAndWait();
        while (!writer.IsCompleted)
        {
            DrainSequence();
            await Task.Yield();
        }
        await writer;
        DrainSequence();
        check(received.Count > 0 && received[^1] == 1000 &&
              received.SequenceEqual(received.Distinct().Order()), "concurrent tick drain is atomic and retains final latest input");
        Console.WriteLine("PASS relay concurrent store/drain (1000 inputs)");

        relay.StoreGuestInput("guest", payload);
        check(relay.RemoveMember("host") && relay.IsExpired && relay.HostId == null &&
              relay.DrainGuestInputs() == null && relay.SnapshotRecipients("guest").Length == 0 &&
              !relay.StoreGuestInput("guest", payload), "host departure expires routing");
        bool expiredJoinRejected = false;
        try { relay.AddMember("late-join"); }
        catch (InvalidOperationException) { expiredJoinRejected = true; }
        check(expiredJoinRejected, "expired room cannot assign a replacement host");
        check(!relay.RemoveMember("guest"), "guest departure does not expire another host");
        RoomRelay freshRoom = new();
        check(freshRoom.AddMember("new-host") && !freshRoom.IsExpired, "new room can accept a host");
        Console.WriteLine("PASS relay host expiration, expired join rejection and new room admission");
        return 5;

        void DrainSequence()
        {
            string json = relay.DrainGuestInputs();
            if (json != null) received.Add(JsonNode.Parse(json)["Inputs"][0]["Sequence"].GetValue<int>());
        }
    }
}
