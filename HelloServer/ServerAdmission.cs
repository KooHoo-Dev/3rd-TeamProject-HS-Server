using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace HelloServer;

// 서버 전체 입장 관리. 동시 접속 상한, 입장 대기열, 종료 예고 뒤 입장 막기를 맡는다.
// 방 하나의 정원(4명)은 RoomHub가 본다.
public class ServerAdmission
{
    private const int QueueCheckMilliseconds = 1000;
    private const string AdmissionLog = "[Admission]";

    // ── 설정 ──
    private readonly int maxConnections;

    // ── 상태 (gate 안에서만 읽고 쓴다) ──
    private readonly object gate = new object();
    private readonly List<WebSocket> waitingSockets = new List<WebSocket>(); // 대기열. 앞이 먼저 들어간다
    private int seatedCount;                // 자리를 받은 접속 수
    private DateTimeOffset? closeAt;        // null이면 열려 있음. 값이 있으면 그 시각에 서버가 꺼진다

    public ServerAdmission(int maxConnections)
    {
        this.maxConnections = maxConnections;
    }

    // 자리가 날 때까지 기다린다.
    // true: 자리를 받았다. 연결이 끝나면 반드시 ReleaseSeat를 부른다.
    // false: 서버가 꺼지는 중이라 돌려보냈다(Close 프레임까지 보냄).
    // 대기 중 연결이 끊기면 순번 알림을 보낼 때 WebSocketException이 난다.
    public async Task<bool> WaitForSeatAsync(WebSocket socket, CancellationToken token)
    {
        lock (gate)
        {
            waitingSockets.Add(socket);
        }

        int lastSentPosition = 0;
        try
        {
            while (true)
            {
                int position;
                bool isClosing;
                bool isSeated;
                lock (gate)
                {
                    position = waitingSockets.IndexOf(socket) + 1;
                    isClosing = closeAt != null;
                    bool isFront = position == 1;
                    bool hasFreeSeat = seatedCount < maxConnections;
                    isSeated = isClosing == false && isFront && hasFreeSeat;
                    if (isSeated)
                    {
                        waitingSockets.RemoveAt(0);
                        seatedCount++;
                    }
                }

                if (isSeated) return true;
                if (isClosing)
                {
                    await RefuseAsync(socket, token);
                    return false;
                }

                // 순번이 바뀔 때만 알린다. 처음 줄을 섰을 때도 한 번 알린다.
                if (position != lastSentPosition)
                {
                    Console.WriteLine($"{AdmissionLog} 동시 접속 {maxConnections}명이 꽉 참. 대기 {position}번");
                    await SendAsync(socket, new QueuedMessage { Position = position }, token);
                    lastSentPosition = position;
                }

                await Task.Delay(QueueCheckMilliseconds, token);
            }
        }
        finally
        {
            // 자리를 받았으면 이미 빠졌다. 끊기거나 돌려보낸 경우에만 여기서 빠진다.
            lock (gate)
            {
                waitingSockets.Remove(socket);
            }
        }
    }

    // 연결이 끝났다. 자리를 돌려주면 대기열 맨 앞이 다음 확인 때 들어간다.
    public void ReleaseSeat()
    {
        lock (gate)
        {
            seatedCount--;
        }
    }

    // 종료 예고를 시작한다. 이 뒤로 새 입장은 돌려보내고, 기다리던 사람도 돌려보낸다.
    public void StartClosing(DateTimeOffset closeTime)
    {
        lock (gate)
        {
            closeAt = closeTime;
        }
        Console.WriteLine($"{AdmissionLog} 종료 예고 시작. 새 입장을 막는다. 종료 시각 {closeTime:yyyy-MM-dd HH:mm:ss zzz}");
    }

    // 꺼질 때까지 남은 초. 예고 전이면 -1.
    public int SecondsUntilClose()
    {
        lock (gate)
        {
            if (closeAt == null) return -1;
            double secondsLeft = (closeAt.Value - DateTimeOffset.UtcNow).TotalSeconds;
            return (int)Math.Max(0, Math.Ceiling(secondsLeft));
        }
    }

    // /status 응답. 메인 메뉴나 운영자가 접속 전에 확인한다.
    public ServerStatus GetStatus()
    {
        lock (gate)
        {
            return new ServerStatus
            {
                IsOpen = closeAt == null,
                Connections = seatedCount,
                MaxConnections = maxConnections,
                Waiting = waitingSockets.Count,
                CloseAt = closeAt?.ToString("o"),
            };
        }
    }

    // 서버가 꺼지는 중이라 들어올 수 없다고 알리고 닫는다.
    private async Task RefuseAsync(WebSocket socket, CancellationToken token)
    {
        await SendAsync(socket, new ServerClosingMessage { SecondsLeft = SecondsUntilClose() }, token);
        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Server Closing", token);
    }

    // 대기 중인 소켓에 보내는 곳은 그 소켓의 WaitForSeatAsync 하나뿐이라 송신 lock이 필요 없다.
    private static async Task SendAsync(WebSocket socket, object message, CancellationToken token)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message, message.GetType()));
        await socket.SendAsync(bytes, WebSocketMessageType.Text, true, token);
    }
}

// GET /status 응답 본문.
public class ServerStatus
{
    public bool IsOpen { get; set; }
    public int Connections { get; set; }
    public int MaxConnections { get; set; }
    public int Waiting { get; set; }
    public string CloseAt { get; set; } // ISO 8601. 예고 전이면 null
}
