using System.Net.Sockets;
using System.Buffers.Binary;
using System.Text.Json;

const int maxPayloadSize = 1024 * 1024;

string host = "176.109.104.203";
int port = 5000;

JsonSerializerOptions jsonOptions = new JsonSerializerOptions
{
    PropertyNameCaseInsensitive = true
};

using TcpClient client = new TcpClient();

Console.WriteLine($"Подключаюсь к {host}:{port}...");

await client.ConnectAsync(host, port);

Console.WriteLine("Подключение установлено");
Console.WriteLine();

NetworkStream stream = client.GetStream();

ChatPacket? promptPacket = await ReceivePacketAsync(stream);

if (promptPacket is null)
{
    Console.WriteLine("Сервер закрыл соединение до ввода имени.");
    return;
}

PrintPacket(promptPacket);

Console.Write("> ");

string? name = await Console.In.ReadLineAsync();

if (string.IsNullOrWhiteSpace(name))
    name = "User";

await SendPacketAsync(stream, new ChatPacket
{
    Type = "login",
    Name = name.Trim()
});

ChatPacket? loginResult = await ReceivePacketAsync(stream);
if (loginResult is not null)
    PrintPacket(loginResult);

ChatPacket? commandsPacket = await ReceivePacketAsync(stream);
if (commandsPacket is not null)
    PrintPacket(commandsPacket);

Task readingTask = ReadMessagesFromServerAsync(stream);
Task writingTask = WriteMessagesToServerAsync(stream);

await Task.WhenAny(readingTask, writingTask);

Console.WriteLine("Клиент завершает заботу");

async Task ReadMessagesFromServerAsync(NetworkStream stream)
{
    while (true)
    {
        ChatPacket? packet;

        try
        {
            packet = await ReceivePacketAsync(stream);
        }
        catch (Exception ex)
        {
            Console.WriteLine();
            Console.WriteLine($"Ошибка чтения: {ex.Message}");
            break;
        }

        if (packet is null)
        {
            Console.WriteLine();
            Console.WriteLine("Сервер закрыл соединение");
            break;
        }

        PrintPacket(packet);
    }
}

async Task WriteMessagesToServerAsync(NetworkStream stream)
{
    while (true)
    {
        Console.Write("> ");

        string? input = await Console.In.ReadLineAsync();

        if (input is null)
            break;
        
        if (string.IsNullOrWhiteSpace(input))
            continue;
        
        ChatPacket packet = ParseInput(input);

        await SendPacketAsync(stream, packet);

        if (packet.Type.Equals("exit", StringComparison.OrdinalIgnoreCase))
            break;
    }
}


ChatPacket ParseInput(string input)
{
    if (input.Equals("/exit", StringComparison.OrdinalIgnoreCase))
    {
        return new ChatPacket
        {
            Type = "exit"
        };
    }

    if (input.Equals("/users", StringComparison.OrdinalIgnoreCase))
    {
        return new ChatPacket
        {
            Type = "users"
        };
    }

    if (input.StartsWith("/name ", StringComparison.OrdinalIgnoreCase))
    {
        string newName = input.Substring("/name ".Length).Trim();

        return new ChatPacket
        {
            Type = "name",
            Name = newName
        };
    }

    if (input.StartsWith("/private ", StringComparison.OrdinalIgnoreCase))
    {
        string rest = input.Substring("/private ".Length).Trim();

        string[] parts = rest.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);

        if (parts.Length < 2)
        {
            return new ChatPacket
            {
                Type = "error",
                Text = "Использование: /private {name} {message}"
            };
        }

        return new ChatPacket
        {
            Type = "private",
            To = parts[0],
            Text = parts[1]
        };
    }

    return new ChatPacket
    {
        Type = "chat",
        Text = input
    };
}


void PrintPacket(ChatPacket packet)
{
    string type = packet.Type.ToLower();

    if (type == "system")
    {
        Console.WriteLine();
        Console.WriteLine($"[system] {packet.Text}");
        return;
    }

    if (type == "error")
    {
        Console.WriteLine();
        Console.WriteLine($"[error] {packet.Text}");
        return;
    }
    
    if (type == "private")
    {
        Console.WriteLine();
        Console.WriteLine($"[private] {packet.Name} {packet.Text}");
        return;
    }

    if (type == "chat")
    {
        Console.WriteLine();
        Console.WriteLine($"{packet.Name}: {packet.Text}");
        return;
    }

    Console.WriteLine();
    Console.WriteLine($"{packet.Name} {packet.Text}");
}


async Task SendPacketAsync(NetworkStream stream, ChatPacket packet)
{
    byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(packet, jsonOptions);

    if (jsonBytes.Length > maxPayloadSize)
        throw new InvalidOperationException("Слишком большой пакет");
    
    byte[] lengthBytes = new byte[4];

    BinaryPrimitives.WriteInt32BigEndian(lengthBytes, jsonBytes.Length);

    await stream.WriteAsync(lengthBytes);
    await stream.WriteAsync(jsonBytes);
}


async Task<ChatPacket?> ReceivePacketAsync(NetworkStream stream)
{
    byte[] lengthBytes = new byte[4];

    try
    {
        await stream.ReadExactlyAsync(lengthBytes);
    }
    catch (EndOfStreamException)
    {
        return null;
    }

    int length = BinaryPrimitives.ReadInt32BigEndian(lengthBytes);

    if (length <= 0 || length > maxPayloadSize)
        throw new InvalidOperationException($"Неправильная длина пакета: {length}");
    
    byte[] jsonBytes = new byte[length];

    await stream.ReadExactlyAsync(jsonBytes);

    return JsonSerializer.Deserialize<ChatPacket>(jsonBytes, jsonOptions);
}


public class ChatPacket
{
    public string Type { get; set; } = "";
    public string? Name { get; set; }
    public string? Text { get; set; }
    public string? To { get; set; }
}