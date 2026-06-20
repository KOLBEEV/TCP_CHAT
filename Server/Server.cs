using System.Net;
using System.Net.Sockets;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Buffers.Binary;

const int port = 5000;
const int maxPayloadSize = 1024 * 1024;

int nextClientId = 0;

ConcurrentDictionary<int, ChatClient> clients = new();

JsonSerializerOptions jsonOptions = new JsonSerializerOptions
{
    PropertyNameCaseInsensitive = true
};

TcpListener listener = new TcpListener(IPAddress.Any, port);

listener.Start();

Console.WriteLine($"Чат-сервер запущен на порту {port}");
Console.WriteLine("Для остановки нажми Ctrl+C");
Console.WriteLine();

while (true)
{
    Console.WriteLine("Ожидаю нового клиента...");

    TcpClient tcpClient = await listener.AcceptTcpClientAsync();

    int clientId = ++nextClientId;

    Console.WriteLine($"Новый клиент подключился. Id = {clientId}");

    _ = HandleClientAsync(clientId, tcpClient);
}


async Task HandleClientAsync(int clientId, TcpClient tcpClient)
{
    ChatClient? chatClient = null;

    using (tcpClient)
    {
        try
        {
            NetworkStream stream = tcpClient.GetStream();

            await SendPacketAsync(stream, new ChatPacket
            {
               Type = "system",
               Text = "Введите своё имя:" 
            });

            ChatPacket? loginPacket = await ReceivePacketAsync(stream);

            string name = NormalizeName(loginPacket?.Name, clientId);

            if (IsNameTaken(name))
                name = $"{name}_{clientId}";
            
            chatClient = new ChatClient(clientId, name, stream);

            clients[clientId] = chatClient;

            Console.WriteLine($"{name} подключился.");

            await SendToClientAsync(chatClient, new ChatPacket
            {
                Type = "system",
                Text = $"Ты вошёл в чат как {name}."
            });

            await SendToClientAsync(chatClient, new ChatPacket
            {
                Type = "system",
                Text = "Команды: /users, /name {new_name}, /private {name} {message}, /exit"
            });

            await BroadcastAsync(new ChatPacket
            {
                Type = "system",
                Text = $"*** {name} вошёл в чат ***"
            }, exceptClientId: clientId);

            while (true)
            {
                ChatPacket? packet = await ReceivePacketAsync(stream);

                if (packet is null)
                {
                    Console.WriteLine($"{chatClient.Name} отключился");
                    break;
                }

                bool shouldExit = await HandleCommandAsync(chatClient, packet);

                if (shouldExit)
                    break;
            }
        }
        catch (IOException)
        {
            Console.WriteLine("Соединение с клиентом оборвалось");
        }
        catch (SocketException ex)
        {
            Console.WriteLine($"Ошибка сокета: {ex.Message}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Ошибка при обработке клиента: {ex.Message}");
        }
        finally
        {
            if (chatClient is not null)
            {
                clients.TryRemove(chatClient.Id, out _);

                await BroadcastAsync(new ChatPacket
                {
                    Type = "system",
                    Text =  $"*** {chatClient.Name} вышел из чата ***"
                }, exceptClientId: chatClient.Id);

                chatClient.SendLock.Dispose();

                Console.WriteLine($"Клиент {chatClient.Name} удалён из списка");
            }
        }
    }
}


async Task<bool> HandleCommandAsync(ChatClient sender, ChatPacket packet)
{
    string type = packet.Type.ToLower();

    if (type == "exit")
    {
        await SendToClientAsync(sender, new ChatPacket
        {
            Type = "system",
            Text = "Пока!"
        });
        
        return true;
    }

    if (type == "users")
    {
        string users = string.Join(", ", clients.Values.Select(client => client.Name));

        await SendToClientAsync(sender, new ChatPacket
        {
            Type = "system",
            Text = $"Пользователи онлайн: {users}"
        });
        
        return false;
    }

    if (type == "name")
    {
        string? newName = packet.Name;

        if (string.IsNullOrWhiteSpace(newName))
        {
            await SendToClientAsync(sender, new ChatPacket
            {
                Type = "error",
                Text = "Использование: /name {new_name}"
            });

            return false;
        }

        newName = newName.Trim();

        if (IsNameTaken(newName))
        {
            await SendToClientAsync(sender, new ChatPacket
            {
                Type = "error",
                Text = $"Имя {newName} уже занято"
            });

            return false;
        }

        string oldName = sender.Name;

        sender.Name = newName;

        await SendToClientAsync(sender, new ChatPacket
        {
            Type = "system",
            Text = $"Теперь твоё имя: {newName}"
        });

        await BroadcastAsync(new ChatPacket
        {
            Type = "system",
            Text = $"*** {oldName} теперь известен как {newName} ***"
        }, exceptClientId: sender.Id);

        Console.WriteLine($"{oldName} сменил имя на {newName}");

        return false;
    }

    if (type == "private")
    {
        if (string.IsNullOrWhiteSpace(packet.To) || string.IsNullOrWhiteSpace(packet.Text))
        {
            await SendToClientAsync(sender, new ChatPacket
            {
                Type = "error",
                Text = "Использование: /private {name} {message}"
            });

            return false;
        }

        ChatClient? target = FindClientByName(packet.To);

        if (target is null)
        {
            await SendToClientAsync(sender, new ChatPacket
            {
                Type = "error",
                Text = $"Пользователь {packet.To} не найден"
            });

            return false;
        }

        await SendToClientAsync(target, new ChatPacket
        {
            Type = "private",
            Text = $"[private] {sender.Name}: {packet.Text}"
        });

        await SendToClientAsync(target, new ChatPacket
        {
            Type = "private",
            Text = $"[private to {target.Name}]: {packet.Text}"
        });

        Console.WriteLine($"[private] {sender.Name} -> {target.Name}: {packet.Text}");

        return false;
    }

    if (type == "chat")
    {
        if (string.IsNullOrWhiteSpace(packet.Text))
            return false;
        
        ChatPacket chatPacket = new ChatPacket
        {
            Type = "chat",
            Name = sender.Name,
            Text = packet.Text
        };

        Console.WriteLine($"{sender.Name}: {packet.Text}");

        await BroadcastAsync(chatPacket, exceptClientId: sender.Id);

        return false;
    }

    await SendToClientAsync(sender, new ChatPacket
    {
        Type = "error",
        Text = $"Неизвестная команда: /{packet.Type}"
    });

    return false;
}


async Task BroadcastAsync(ChatPacket packet, int? exceptClientId = null)
{
    foreach (ChatClient client in clients.Values)
    {
        if (exceptClientId is not null && client.Id == exceptClientId.Value)
            continue;
        
        await SendToClientAsync(client, packet);
    }
}


async Task SendToClientAsync(ChatClient client, ChatPacket packet)
{
    await client.SendLock.WaitAsync();

    try
    {
        await SendPacketAsync(client.Stream, packet);
    }
    catch{}
    finally
    {
        client.SendLock.Release();
    }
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


string NormalizeName(string? name, int clientId)
{
    if (string.IsNullOrWhiteSpace(name))
        return $"User{clientId}";

    return name.Trim();    
}


bool IsNameTaken(string name)
{
    return clients.Values.Any(client =>
        client.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
}


ChatClient? FindClientByName(string name)
{
    return clients.Values.FirstOrDefault(client =>
        client.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
}


public sealed class ChatClient
{
    public ChatClient(int id, string name, NetworkStream stream)
    {
        Id = id;
        Name = name;
        Stream = stream;
    }

    public int Id { get; }
    public string Name { get; set; }
    public NetworkStream Stream { get; }
    public SemaphoreSlim SendLock { get; } = new SemaphoreSlim(1, 1);
}


public class ChatPacket
{
    public string Type { get; set; } = "";
    public string? Name { get; set; }
    public string? Text { get; set; }
    public string? To { get; set; }
}