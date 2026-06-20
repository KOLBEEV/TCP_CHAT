using System.Buffers.Binary;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

const string tcpChatServerHost = "176.109.104.203";
const int tcpChatServerPort = 5000;
const int maxPayloadSize = 1024 * 1024;

JsonSerializerOptions jsonOptions = new JsonSerializerOptions
{
    PropertyNameCaseInsensitive = true
};

var builder = WebApplication.CreateBuilder(args);

var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(30)
});

app.Map("/ws", async context =>
{
    if (!context.WebSockets.IsWebSocketRequest)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        await context.Response.WriteAsync("Expected WebSocket request");
        return;
    }

    using WebSocket browserSocket = await context.WebSockets.AcceptWebSocketAsync();

    Console.WriteLine("Браузер подключился");

    await BridgeBrowserToTcpChatAsync(browserSocket);

    Console.WriteLine("Браузер отключился");
});

app.Run();

async Task BridgeBrowserToTcpChatAsync(WebSocket browserSocket)
{
    using TcpClient tcpClient = new TcpClient();

    try
    {
        await tcpClient.ConnectAsync(tcpChatServerHost, tcpChatServerPort);

        Console.WriteLine("WebChatGateway подключился к TCP chat server");

        NetworkStream tcpStream = tcpClient.GetStream();

        string? firstBrowserMessage = await ReceiveWebSocketTextAsync(
            browserSocket,
            CancellationToken.None);

        if (firstBrowserMessage is null)
        {
            return;
        }

        ChatPacket? loginPacket = JsonSerializer.Deserialize<ChatPacket>(
            firstBrowserMessage,
            jsonOptions);

        if (loginPacket is null ||
            !loginPacket.Type.Equals("login", StringComparison.OrdinalIgnoreCase))
        {
            await SendPacketToWebSocketAsync(browserSocket, new ChatPacket
            {
                Type = "error",
                Text = "Первый пакет должен быть login"
            }, CancellationToken.None);

            return;
        }

        ChatPacket? namePromptFromTcpServer = await ReceivePacketFromTcpAsync(
            tcpStream,
            CancellationToken.None);

        if (namePromptFromTcpServer is null)
        {
            await SendPacketToWebSocketAsync(browserSocket, new ChatPacket
            {
                Type = "error",
                Text = "TCP-сервер закрыл соединение до логина"
            }, CancellationToken.None);

            return;
        }

        await SendPacketToTcpAsync(
            tcpStream,
            loginPacket,
            CancellationToken.None);

        using CancellationTokenSource cts = new CancellationTokenSource();

        Task browserToTcpTask = BrowserToTcpAsync(
            browserSocket,
            tcpStream,
            cts.Token);

        Task tcpToBrowserTask = TcpToBrowserAsync(
            tcpStream,
            browserSocket,
            cts.Token);

        await Task.WhenAny(browserToTcpTask, tcpToBrowserTask);

        cts.Cancel();

        try
        {
            if (browserSocket.State == WebSocketState.Open ||
                browserSocket.State == WebSocketState.CloseReceived)
            {
                await browserSocket.CloseAsync(
                    WebSocketCloseStatus.NormalClosure,
                    "Bridge closed",
                    CancellationToken.None);
            }
        }
        catch
        {
            // Соединение могло уже закрыться.
        }
    }
    catch (SocketException ex)
    {
        Console.WriteLine($"Не удалось подключиться к TCP-серверу: {ex.Message}");

        if (browserSocket.State == WebSocketState.Open)
        {
            await SendPacketToWebSocketAsync(browserSocket, new ChatPacket
            {
                Type = "error",
                Text = "Не удалось подключиться к TCP-серверу на 5000 порту"
            }, CancellationToken.None);
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine($"Ошибка шлюза: {ex.Message}");

        if (browserSocket.State == WebSocketState.Open)
        {
            await SendPacketToWebSocketAsync(browserSocket, new ChatPacket
            {
                Type = "error",
                Text = ex.Message
            }, CancellationToken.None);
        }
    }
}

async Task BrowserToTcpAsync(
    WebSocket browserSocket,
    NetworkStream tcpStream,
    CancellationToken cancellationToken)
{
    try
    {
        while (!cancellationToken.IsCancellationRequested &&
               browserSocket.State == WebSocketState.Open)
        {
            string? text = await ReceiveWebSocketTextAsync(
                browserSocket,
                cancellationToken);

            if (text is null)
            {
                break;
            }

            ChatPacket? packet = JsonSerializer.Deserialize<ChatPacket>(
                text,
                jsonOptions);

            if (packet is null)
            {
                continue;
            }

            await SendPacketToTcpAsync(
                tcpStream,
                packet,
                cancellationToken);

            if (packet.Type.Equals("exit", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
        }
    }
    catch
    {
        // Браузер мог закрыть вкладку или соединение могло оборваться.
    }
}

async Task TcpToBrowserAsync(
    NetworkStream tcpStream,
    WebSocket browserSocket,
    CancellationToken cancellationToken)
{
    try
    {
        while (!cancellationToken.IsCancellationRequested &&
               browserSocket.State == WebSocketState.Open)
        {
            ChatPacket? packet = await ReceivePacketFromTcpAsync(
                tcpStream,
                cancellationToken);

            if (packet is null)
            {
                break;
            }

            await SendPacketToWebSocketAsync(
                browserSocket,
                packet,
                cancellationToken);
        }
    }
    catch
    {
        // TCP-сервер мог закрыть соединение.
    }
}

async Task<string?> ReceiveWebSocketTextAsync(
    WebSocket socket,
    CancellationToken cancellationToken)
{
    byte[] buffer = new byte[4096];

    using MemoryStream memoryStream = new MemoryStream();

    while (true)
    {
        WebSocketReceiveResult result = await socket.ReceiveAsync(
            buffer,
            cancellationToken);

        if (result.MessageType == WebSocketMessageType.Close)
        {
            return null;
        }

        if (result.MessageType != WebSocketMessageType.Text)
        {
            continue;
        }

        memoryStream.Write(buffer, 0, result.Count);

        if (memoryStream.Length > maxPayloadSize)
        {
            throw new InvalidOperationException("WebSocket-сообщение слишком большое");
        }

        if (result.EndOfMessage)
        {
            break;
        }
    }

    return Encoding.UTF8.GetString(memoryStream.ToArray());
}

async Task SendPacketToWebSocketAsync(
    WebSocket socket,
    ChatPacket packet,
    CancellationToken cancellationToken)
{
    byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(packet, jsonOptions);

    await socket.SendAsync(
        jsonBytes,
        WebSocketMessageType.Text,
        endOfMessage: true,
        cancellationToken);
}

async Task SendPacketToTcpAsync(
    NetworkStream stream,
    ChatPacket packet,
    CancellationToken cancellationToken)
{
    byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(packet, jsonOptions);

    if (jsonBytes.Length > maxPayloadSize)
    {
        throw new InvalidOperationException("TCP-пакет слишком большой");
    }

    byte[] lengthBytes = new byte[4];

    BinaryPrimitives.WriteInt32BigEndian(lengthBytes, jsonBytes.Length);

    await stream.WriteAsync(lengthBytes, cancellationToken);
    await stream.WriteAsync(jsonBytes, cancellationToken);
}

async Task<ChatPacket?> ReceivePacketFromTcpAsync(
    NetworkStream stream,
    CancellationToken cancellationToken)
{
    byte[] lengthBytes = new byte[4];

    try
    {
        await stream.ReadExactlyAsync(lengthBytes, cancellationToken);
    }
    catch (EndOfStreamException)
    {
        return null;
    }

    int length = BinaryPrimitives.ReadInt32BigEndian(lengthBytes);

    if (length <= 0 || length > maxPayloadSize)
    {
        throw new InvalidOperationException($"Некорректная длина TCP-пакета: {length}");
    }

    byte[] jsonBytes = new byte[length];

    await stream.ReadExactlyAsync(jsonBytes, cancellationToken);

    return JsonSerializer.Deserialize<ChatPacket>(jsonBytes, jsonOptions);
}

public class ChatPacket
{
    public string Type { get; set; } = "";
    public string? Name { get; set; }
    public string? Text { get; set; }
    public string? To { get; set; }
}
