extern alias UnityWire;

using System.Collections;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HelloServer;
using UnitySnapshot = UnityWire::HelloServer.SnapshotMessage;

int passed = 0;
void Check(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException(description);
}

// Compile the real Unity DTO source as a separate assembly, without Unity or NuGet.
// Both sides use System.Text.Json here; this checks DTO shape and field retention,
// not the Unity runtime's Newtonsoft.Json implementation.
Assembly unityAssembly = typeof(UnitySnapshot).Assembly;
foreach (Type unityType in unityAssembly.GetExportedTypes())
{
    Type serverType = typeof(SnapshotMessage).Assembly.GetType(unityType.FullName, true);
    PropertyInfo[] properties = unityType.GetProperties();
    Check(properties.Length == serverType.GetProperties().Length,
        $"{unityType.Name}: property count differs");
    foreach (PropertyInfo property in properties)
    {
        PropertyInfo serverProperty = serverType.GetProperty(property.Name);
        Check(serverProperty != null && serverProperty.PropertyType.ToString() == property.PropertyType.ToString(),
            $"{unityType.Name}.{property.Name}: wire name/type differs");
    }

    object fixture = CreateFixture(unityType);
    string sent = JsonSerializer.Serialize(fixture, unityType);
    object serverValue = JsonSerializer.Deserialize(sent, serverType);
    string relayed = JsonSerializer.Serialize(serverValue, serverType);
    object received = JsonSerializer.Deserialize(relayed, unityType);
    Check(JsonNode.DeepEquals(JsonNode.Parse(sent),
            JsonNode.Parse(JsonSerializer.Serialize(received, unityType))),
        $"{unityType.Name}: Unity DTO -> server DTO -> Unity DTO loses values");
    Console.WriteLine($"PASS DTO shape and non-default JSON roundtrip: {unityType.Name}");
    passed++;
}

passed += await RelayChecks.RunAsync(Check);

using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));
CancellationToken token = timeout.Token;
Room room = new("WIRE", 0);
using (FailedWelcomeSocket failedWelcome = new())
{
    await room.HandleAsync(failedWelcome, "failed-id", token);
    Check(room.IsEmpty, "failed welcome must not register a socket member");
}
using SocketPair host = await SocketPair.ConnectAsync(token);
using SocketPair guest = await SocketPair.ConnectAsync(token);
Task hostHandle = room.HandleAsync(host.Server, "host-id", token);
Task guestHandle = Task.CompletedTask;
try
{
    await SendAsync(host.Client, new HelloMessage { NickName = "Host", R = 0.25f }, token);
    WelcomeMessage hostWelcome = await ReadAsync<WelcomeMessage>(host.Client, "welcome", token);
    Check(hostWelcome.RoomCode == "WIRE" && hostWelcome.User.Id == "host-id" &&
          hostWelcome.User.IsHost && hostWelcome.Users.Length == 0, "first member is host");
    Console.WriteLine("PASS first client welcome and host role");
    passed++;
    Console.WriteLine("PASS failed welcome leaves no ghost host in relay or socket members");
    passed++;

    guestHandle = room.HandleAsync(guest.Server, "guest-id", token);
    await SendAsync(guest.Client, new HelloMessage { NickName = "Guest", B = 0.75f }, token);
    WelcomeMessage guestWelcome = await ReadAsync<WelcomeMessage>(guest.Client, "welcome", token);
    JoinMessage joined = await ReadAsync<JoinMessage>(host.Client, "join", token);
    Check(guestWelcome.User.Id == "guest-id" && !guestWelcome.User.IsHost &&
          guestWelcome.Users.Length == 1 && guestWelcome.Users[0].Id == hostWelcome.User.Id &&
          guestWelcome.Users[0].IsHost && joined.User.Id == guestWelcome.User.Id &&
          joined.User.NickName == "Guest" && joined.User.B == 0.75f,
        "newcomer welcome and existing member join preserve identities");
    Console.WriteLine("PASS second client welcome, existing host join, unchanged host identity");
    passed++;

    using (CancellationTokenSource inputPumpCancellation = CancellationTokenSource.CreateLinkedTokenSource(token))
    {
        Task inputPump = PumpInputsAsync(room, inputPumpCancellation.Token);
        try
        {
            await SendAsync(guest.Client, new SnapshotMessage { CurrentBridgeCount = -99 }, token);
            JsonObject inputPayload = (JsonObject)JsonSerializer.SerializeToNode(new GuestInputMessage
            {
                Id = "spoofed-id", X = 0.5f, Y = -0.75f,
                IsLeftShiftHold = true, IsRightShiftHold = true,
                IsBuildKeyHold = true
            });
            inputPayload["FutureInput"] = JsonNode.Parse("""{"Id":"nested-id","Modes":["new",null,true],"Large":12345678901234567890}""");
            await SendAsync(guest.Client, inputPayload, token);
            string groupedJson = await ReadRawAsync(host.Client, "inputGroup", token);
            GuestInputGroupMessage inputs = JsonSerializer.Deserialize<GuestInputGroupMessage>(groupedJson);
            Check(inputs.Inputs.Count == 1 && inputs.Inputs[0].Id == "guest-id" &&
                  inputs.Inputs[0].X == 0.5f && inputs.Inputs[0].Y == -0.75f &&
                  inputs.Inputs[0].IsLeftShiftHold && inputs.Inputs[0].IsRightShiftHold &&
                  inputs.Inputs[0].IsBuildKeyHold,
                "guest input uses assigned identity and retains button values");
            Console.WriteLine("PASS guest input relay and spoofed ID replacement");
            passed++;
            inputPayload["Id"] = "guest-id";
            Check(JsonNode.DeepEquals(JsonNode.Parse(groupedJson)["Inputs"][0], inputPayload),
                "input relay preserves unknown nested fields and only replaces top-level Id");
            Console.WriteLine("PASS guest snapshot rejection and unknown guest input fields over WebSocket");
            passed++;
        }
        finally
        {
            inputPumpCancellation.Cancel();
            await inputPump;
        }
    }

    UnitySnapshot snapshot = (UnitySnapshot)CreateFixture(typeof(UnitySnapshot));
    snapshot.Players[0].Id = hostWelcome.User.Id;
    await SendAsync(host.Client, snapshot, token);
    UnitySnapshot receivedSnapshot = await ReadAsync<UnitySnapshot>(guest.Client, "snapshot", token);
    Check(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(snapshot), JsonSerializer.SerializeToNode(receivedSnapshot)),
        "host snapshot relay must retain all Unity fields");
    Console.WriteLine("PASS host snapshot relay with all non-default Unity DTO fields");
    passed++;
    const string futureSnapshot = """
        { "Type" : "snapshot", "FutureWorld": { "Nested": [true, null, {"Id":"world-id"}], "Large": 12345678901234567890 }, "Version" : 9 }
        """;
    await host.Client.SendAsync(Encoding.UTF8.GetBytes(futureSnapshot), WebSocketMessageType.Text, true, token);
    Check(await ReadRawAsync(guest.Client, "snapshot", token) == futureSnapshot,
        "snapshot must preserve its original JSON text");
    Console.WriteLine("PASS snapshot original JSON text and unknown fields over WebSocket");
    passed++;
    foreach (string unicode in new[] { "한😀끝", "😀한끝" })
    {
        const string prefix = "{\"Type\":\"snapshot\",\"Text\":\"";
        string fragmentedSnapshot = prefix + new string('x', 4095 - Encoding.UTF8.GetByteCount(prefix)) + unicode + "\"}";
        byte[] fragmentedBytes = Encoding.UTF8.GetBytes(fragmentedSnapshot);
        // The first fragment ends after the first byte of a multibyte character.
        await host.Client.SendAsync(fragmentedBytes.AsMemory(0, 4096), WebSocketMessageType.Text, false, token);
        await host.Client.SendAsync(fragmentedBytes.AsMemory(4096), WebSocketMessageType.Text, true, token);
        Check(await ReadRawAsync(guest.Client, "snapshot", token) == fragmentedSnapshot,
            $"fragmented UTF-8 snapshot must preserve exact JSON ({unicode})");
        Console.WriteLine($"PASS fragmented snapshot UTF-8 at 4096-byte boundary ({unicode})");
        passed++;
    }

    // Guest가 보낸 event는 Host에게 가지 않는다. 같은 수신 루프에서 먼저 처리되므로
    // 막지 못했다면 Host는 guestEvent보다 event를 먼저 받는다.
    await SendTextAsync(guest.Client, """{"Type":"event","Events":[{"Kind":"respawnStarted","PlayerId":"guest-id"}]}""", token);
    JsonObject guestEvent = (JsonObject)JsonSerializer.SerializeToNode(new GuestEventMessage { Id = "spoofed-id", Kind = "respawn" });
    guestEvent["Future"] = JsonNode.Parse("""{"Id":"nested-id","Flags":[true,null]}""");
    await SendAsync(guest.Client, guestEvent, token);
    string relayedGuestEvent = await ReadRawAsync(host.Client, "guestEvent", token);
    guestEvent["Id"] = "guest-id";
    Check(JsonNode.DeepEquals(JsonNode.Parse(relayedGuestEvent), guestEvent),
        "guest event reaches host with server-stamped Id and unknown fields; guest event messages are dropped");
    Console.WriteLine("PASS guest event relay to host, spoofed ID replacement, guest-sent event rejection");
    passed++;

    // 스냅샷 채널은 최신 하나만 남기지만 이벤트는 하나도 빠지면 안 된다.
    // 이벤트와 스냅샷을 번갈아 몰아 보내도 Guest는 이벤트를 원문 그대로, 보낸 순서대로 모두 받는다.
    string[] hostEvents = Enumerable.Range(1, 20).Select(i =>
        $$"""{"Type":"event","Events":[{"Kind":"itemPickedUp","PlayerId":"host-id","ItemId":{{i}}}],"Future":[{{i}},null]}""").ToArray();
    foreach (string hostEvent in hostEvents)
    {
        await SendTextAsync(host.Client, hostEvent, token);
        await SendTextAsync(host.Client, futureSnapshot, token);
    }
    List<string> receivedEvents = new();
    while (receivedEvents.Count < hostEvents.Length)
    {
        string json = await ReadRawAsync(guest.Client, null, token);
        string type = JsonSerializer.Deserialize<TypeOnly>(json).Type;
        if (type == "event") receivedEvents.Add(json);
        else Check(type == "snapshot", $"unexpected message between host events: {type}");
    }
    Check(receivedEvents.SequenceEqual(hostEvents), "host events reach guests verbatim, without loss, in order");
    Console.WriteLine($"PASS {hostEvents.Length} host events interleaved with snapshots arrive verbatim and in order");
    passed++;

    await guest.Client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "test done", token);
    await guestHandle.WaitAsync(token);
    LeaveMessage leave = await ReadAsync<LeaveMessage>(host.Client, "leave", token);
    Check(leave.Id == guestWelcome.User.Id, "guest leave must identify departing guest");
    Console.WriteLine("PASS guest leave notification");
    passed++;

    await host.Client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "test done", token);
    await hostHandle.WaitAsync(token);
    Check(room.IsEmpty, "room is empty after both clients leave");
    Console.WriteLine("PASS host leave and empty room");
    passed++;
}
finally
{
    host.Client.Abort();
    guest.Client.Abort();
    await Task.WhenAll(hostHandle, guestHandle);
    room.StopWriteToAllChannel();
}

RoomHub hub = new(30, 0, new ServerAdmission(100));
using (SocketPair expiringHost = await SocketPair.ConnectAsync(token))
using (SocketPair expiringGuest = await SocketPair.ConnectAsync(token))
{
    Task expiringHostHandle = hub.HandleAsync("REJOIN", expiringHost.Server, token);
    await SendAsync(expiringHost.Client, new HelloMessage { NickName = "Expiring host" }, token);
    await ReadAsync<WelcomeMessage>(expiringHost.Client, "welcome", token);
    Task expiringGuestHandle = hub.HandleAsync("REJOIN", expiringGuest.Server, token);
    await SendAsync(expiringGuest.Client, new HelloMessage { NickName = "Remaining guest" }, token);
    await ReadAsync<WelcomeMessage>(expiringGuest.Client, "welcome", token);
    await ReadAsync<JoinMessage>(expiringHost.Client, "join", token);
    await expiringHost.Client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "host leaves first", token);
    await Task.WhenAll(expiringHostHandle, expiringGuestHandle).WaitAsync(token);
    Console.WriteLine("PASS RoomHub host departure terminates remaining guest session");
    passed++;
}
using (SocketPair rejoiningHost = await SocketPair.ConnectAsync(token))
{
    Task rejoiningHandle = hub.HandleAsync("REJOIN", rejoiningHost.Server, token);
    await SendAsync(rejoiningHost.Client, new HelloMessage { NickName = "New host" }, token);
    WelcomeMessage rejoined = await ReadAsync<WelcomeMessage>(rejoiningHost.Client, "welcome", token);
    Check(rejoined.User.IsHost && rejoined.Users.Length == 0, "same room code opens a fresh host session after expiration cleanup");
    await rejoiningHost.Client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", token);
    await rejoiningHandle.WaitAsync(token);
    Console.WriteLine("PASS RoomHub same-code rejoin creates fresh room and host");
    passed++;
}

// Server-wide seat limit: the second connection waits in the queue until the first leaves.
RoomHub fullHub = new(30, 0, new ServerAdmission(1));
using (SocketPair seated = await SocketPair.ConnectAsync(token))
using (SocketPair waiting = await SocketPair.ConnectAsync(token))
{
    Task seatedHandle = fullHub.HandleAsync("FULL", seated.Server, token);
    await SendAsync(seated.Client, new HelloMessage { NickName = "Seated" }, token);
    await ReadAsync<WelcomeMessage>(seated.Client, "welcome", token);
    Task waitingHandle = fullHub.HandleAsync("FULL", waiting.Server, token);
    await SendAsync(waiting.Client, new HelloMessage { NickName = "Waiting" }, token);
    QueuedMessage queued = await ReadAsync<QueuedMessage>(waiting.Client, "queued", token);
    Check(queued.Position == 1, "full server puts the next connection at queue position 1");
    await seated.Client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "free the seat", token);
    await seatedHandle.WaitAsync(token);
    WelcomeMessage admitted = await ReadAsync<WelcomeMessage>(waiting.Client, "welcome", token);
    Check(admitted.User.IsHost, "queued connection enters after the seat is released and reads its buffered hello");
    await waiting.Client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", token);
    await waitingHandle.WaitAsync(token);
    Console.WriteLine("PASS admission queue waits for a free seat");
    passed++;
}

// Close notice: players in rooms hear the countdown, new connections are refused.
RoomHub closingHub = new(30, 0, new ServerAdmission(100));
using (SocketPair player = await SocketPair.ConnectAsync(token))
using (SocketPair late = await SocketPair.ConnectAsync(token))
{
    Task playerHandle = closingHub.HandleAsync("CLOSE", player.Server, token);
    await SendAsync(player.Client, new HelloMessage { NickName = "Player" }, token);
    await ReadAsync<WelcomeMessage>(player.Client, "welcome", token);
    await closingHub.NotifyServerClosingAsync(DateTimeOffset.UtcNow.AddMinutes(10));
    ServerClosingMessage notice = await ReadAsync<ServerClosingMessage>(player.Client, "serverClosing", token);
    Check(notice.SecondsLeft > 590 && notice.SecondsLeft <= 600, "players in rooms receive the seconds left");
    Task lateHandle = closingHub.HandleAsync("LATE", late.Server, token);
    ServerClosingMessage refused = await ReadAsync<ServerClosingMessage>(late.Client, "serverClosing", token);
    WebSocketReceiveResult closeFrame = await late.Client.ReceiveAsync(new ArraySegment<byte>(new byte[16]), token);
    Check(refused.SecondsLeft > 0 && closeFrame.MessageType == WebSocketMessageType.Close &&
          late.Client.CloseStatusDescription == "Server Closing", "new connection is refused with notice and Close");
    await lateHandle.WaitAsync(token);
    await player.Client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", token);
    await playerHandle.WaitAsync(token);
    Console.WriteLine("PASS close notice reaches rooms and refuses new connections");
    passed++;
}
Console.WriteLine($"PASS {passed} checks");

static object CreateFixture(Type type)
{
    if (type == typeof(string)) return "wire-value";
    if (type == typeof(bool)) return true;
    if (type == typeof(int)) return 7;
    if (type == typeof(float)) return 1.25f;
    if (type.IsArray)
    {
        Array array = Array.CreateInstance(type.GetElementType(), 1);
        array.SetValue(CreateFixture(type.GetElementType()), 0);
        return array;
    }
    if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
    {
        IList list = (IList)Activator.CreateInstance(type);
        list.Add(CreateFixture(type.GetGenericArguments()[0]));
        return list;
    }
    object value = Activator.CreateInstance(type);
    foreach (PropertyInfo property in type.GetProperties())
    {
        // Preserve actual discriminator defaults so fixtures remain valid messages.
        if (property.Name != "Type") property.SetValue(value, CreateFixture(property.PropertyType));
    }
    return value;
}

static async Task SendAsync<T>(WebSocket socket, T message, CancellationToken token)
{
    byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(message);
    await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, token);
}

static async Task<T> ReadAsync<T>(WebSocket socket, string expectedType, CancellationToken token)
{
    return JsonSerializer.Deserialize<T>(await ReadRawAsync(socket, expectedType, token));
}

static async Task SendTextAsync(WebSocket socket, string json, CancellationToken token)
{
    await socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, token);
}

// expectedType이 null이면 종류를 가리지 않고 다음 메시지를 읽는다.
static async Task<string> ReadRawAsync(WebSocket socket, string expectedType, CancellationToken token)
{
    byte[] buffer = new byte[4096];
    using MemoryStream message = new();
    WebSocketReceiveResult result;
    do
    {
        result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), token);
        if (result.MessageType != WebSocketMessageType.Text)
            throw new InvalidOperationException($"Expected {expectedType}; received {result.MessageType}");
        message.Write(buffer, 0, result.Count);
    } while (!result.EndOfMessage);

    string json = Encoding.UTF8.GetString(message.ToArray());
    string actualType = JsonSerializer.Deserialize<TypeOnly>(json).Type;
    if (expectedType != null && actualType != expectedType)
        throw new InvalidOperationException($"Expected {expectedType}; received {actualType}: {json}");
    return json;
}

static async Task PumpInputsAsync(Room room, CancellationToken token)
{
    using PeriodicTimer timer = new(TimeSpan.FromMilliseconds(10));
    try
    {
        while (await timer.WaitForNextTickAsync(token)) await room.SendGuestInputsToHostAsync();
    }
    catch (OperationCanceledException) when (token.IsCancellationRequested) { }
}

// A deterministic welcome-send failure exercises Room's membership commit boundary.
sealed class FailedWelcomeSocket : WebSocket
{
    private WebSocketState state = WebSocketState.Open;
    public override WebSocketState State => state;
    public override WebSocketCloseStatus? CloseStatus => null;
    public override string CloseStatusDescription => null;
    public override string SubProtocol => null;
    public override void Abort() => state = WebSocketState.Aborted;
    public override void Dispose() => state = WebSocketState.Closed;
    public override Task CloseAsync(WebSocketCloseStatus closeStatus, string description, CancellationToken token) => throw new NotSupportedException();
    public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string description, CancellationToken token) => throw new NotSupportedException();
    public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool endOfMessage, CancellationToken token)
        => Task.FromException(new WebSocketException("Injected welcome send failure"));
    public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken token)
    {
        byte[] hello = Encoding.UTF8.GetBytes("""{"Type":"hello","NickName":"Failed welcome"}""");
        hello.AsSpan().CopyTo(buffer.AsSpan());
        return Task.FromResult(new WebSocketReceiveResult(hello.Length, WebSocketMessageType.Text, true));
    }
}

// Real WebSocket framing over a loopback TCP pair; HTTP upgrade/Kestrel are outside this harness.
sealed class SocketPair : IDisposable
{
    private readonly TcpClient client;
    private readonly TcpClient server;
    public WebSocket Client { get; }
    public WebSocket Server { get; }

    private SocketPair(TcpClient client, TcpClient server)
    {
        this.client = client;
        this.server = server;
        Client = WebSocket.CreateFromStream(client.GetStream(), false, null, Timeout.InfiniteTimeSpan);
        Server = WebSocket.CreateFromStream(server.GetStream(), true, null, Timeout.InfiniteTimeSpan);
    }

    public static async Task<SocketPair> ConnectAsync(CancellationToken token)
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        TcpClient client = new();
        ValueTask connect = client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, token);
        TcpClient server = await listener.AcceptTcpClientAsync(token);
        await connect;
        return new SocketPair(client, server);
    }

    public void Dispose()
    {
        Client.Dispose();
        Server.Dispose();
        client.Dispose();
        server.Dispose();
    }
}
