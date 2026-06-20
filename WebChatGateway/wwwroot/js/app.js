let socket = null;
let usersRefreshIntervalId = null;
let reconnectTimeoutId = null;
let pendingAutoUsersRequests = 0;
let reconnectAttempt = 0;
let desiredConnected = false;
let manualDisconnect = false;
let currentUserName = "";

const savedNameKey = "webChatGateway.name";

const nameInput = document.getElementById("nameInput");
const connectButton = document.getElementById("connectButton");
const disconnectButton = document.getElementById("disconnectButton");
const messageInput = document.getElementById("messageInput");
const sendButton = document.getElementById("sendButton");
const messages = document.getElementById("messages");
const statusText = document.getElementById("status");
const usersList = document.getElementById("usersList");
const usersCount = document.getElementById("usersCount");
const connectionPill = document.getElementById("connectionPill");

nameInput.value = localStorage.getItem(savedNameKey) || "";

connectButton.addEventListener("click", () => connect(false));
disconnectButton.addEventListener("click", disconnect);
sendButton.addEventListener("click", sendMessage);

nameInput.addEventListener("keydown", event => {
    if (event.key === "Enter") {
        connect(false);
    }
});

messageInput.addEventListener("keydown", event => {
    if (event.key === "Enter") {
        sendMessage();
    }
});

window.addEventListener("online", () => {
    if (desiredConnected && !isSocketOpen()) {
        scheduleReconnect(0);
    }
});

document.addEventListener("visibilitychange", () => {
    if (!document.hidden && desiredConnected && !isSocketOpen()) {
        scheduleReconnect(0);
    }
});

registerServiceWorker();

function connect(isReconnect) {
    const name = nameInput.value.trim();

    if (!name) {
        addMessage("error", "[error] Введи имя");
        return;
    }

    if (socket && (socket.readyState === WebSocket.OPEN || socket.readyState === WebSocket.CONNECTING)) {
        return;
    }

    currentUserName = name;
    desiredConnected = true;
    manualDisconnect = false;
    localStorage.setItem(savedNameKey, name);
    clearReconnectTimer();
    requestNotificationPermission();

    setConnectionState(isReconnect ? "reconnecting" : "connecting");

    const protocol = location.protocol === "https:" ? "wss" : "ws";
    const url = `${protocol}://${location.host}/ws`;

    socket = new WebSocket(url);

    socket.onopen = () => {
        reconnectAttempt = 0;
        setConnectionState("connected");

        addMessage("system", isReconnect
            ? "[system] Соединение восстановлено"
            : "[system] WebSocket соединение открыто");

        sendPacket({
            type: "login",
            name: currentUserName
        });

        startUsersRefresh();
    };

    socket.onmessage = event => {
        const packet = JSON.parse(event.data);
        printPacket(packet);
    };

    socket.onclose = () => {
        socket = null;
        stopUsersRefresh();
        updateUsers([]);

        if (desiredConnected && !manualDisconnect) {
            setConnectionState("reconnecting");
            addMessage("system", "[system] Соединение потеряно, пробую переподключиться");
            scheduleReconnect();
            return;
        }

        setConnectionState("disconnected");
        addMessage("system", "[system] WebSocket соединение закрыто");
    };

    socket.onerror = () => {
        addMessage("error", "[error] Ошибка WebSocket");
    };
}

function disconnect() {
    desiredConnected = false;
    manualDisconnect = true;
    clearReconnectTimer();

    if (socket && socket.readyState === WebSocket.OPEN) {
        sendPacket({
            type: "exit"
        });

        socket.close();
        return;
    }

    if (socket) {
        socket.close();
    }

    socket = null;
    stopUsersRefresh();
    updateUsers([]);
    setConnectionState("disconnected");
}

function sendMessage() {
    const input = messageInput.value.trim();

    if (!input) {
        return;
    }

    const packet = parseInput(input);

    if (packet.type === "error") {
        printPacket(packet);
        return;
    }

    sendPacket(packet);

    if (packet.type === "chat") {
        addMessage("chat", `Вы: ${packet.text}`);
    }

    if (packet.type === "private") {
        addMessage("private", `[private to ${packet.to}]: ${packet.text}`);
    }

    messageInput.value = "";

    if (packet.type === "exit") {
        disconnect();
    }
}

function sendPacket(packet) {
    if (!isSocketOpen()) {
        addMessage("error", "[error] Нет подключения");
        return;
    }

    socket.send(JSON.stringify(packet));
}

function parseInput(input) {
    if (input.toLowerCase() === "/exit") {
        return {
            type: "exit"
        };
    }

    if (input.toLowerCase() === "/users") {
        return {
            type: "users"
        };
    }

    if (input.toLowerCase().startsWith("/name ")) {
        const nextName = input.substring("/name ".length).trim();
        currentUserName = nextName;
        localStorage.setItem(savedNameKey, nextName);

        return {
            type: "name",
            name: nextName
        };
    }

    if (input.toLowerCase().startsWith("/private ")) {
        const rest = input.substring("/private ".length).trim();
        const firstSpace = rest.indexOf(" ");

        if (firstSpace === -1) {
            return {
                type: "error",
                text: "Использование: /private Name Message"
            };
        }

        return {
            type: "private",
            to: rest.substring(0, firstSpace),
            text: rest.substring(firstSpace + 1)
        };
    }

    return {
        type: "chat",
        text: input
    };
}

function printPacket(packet) {
    const type = (packet.type || packet.Type || "").toLowerCase();
    const name = packet.name || packet.Name || "";
    const text = packet.text || packet.Text || "";
    const users = packet.users || packet.Users || [];

    if (type === "users") {
        if (users.length > 0) {
            updateUsers(users);
            return;
        }

        const wasUsersList = tryUpdateUsersFromText(text);

        if (!wasUsersList) {
            updateUsersFromUnknownUsersText(text);
        }

        return;
    }

    if (type === "system") {
        const wasUsersList = tryUpdateUsersFromText(text);

        if (wasUsersList) {
            return;
        }

        if (pendingAutoUsersRequests > 0) {
            pendingAutoUsersRequests--;
            updateUsersFromUnknownUsersText(text);
            return;
        }

        addMessage("system", `[system] ${text}`);
        return;
    }

    if (type === "error") {
        addMessage("error", `[error] ${text}`);
        return;
    }

    if (type === "private") {
        addMessage("private", `[private] ${name}: ${text}`);
        notifyIncomingMessage("Личное сообщение", `${name}: ${text}`);
        return;
    }

    if (type === "chat") {
        addMessage("chat", `${name}: ${text}`);

        if (!isOwnMessage(name)) {
            notifyIncomingMessage(name || "Новое сообщение", text);
        }

        return;
    }

    addMessage("system", `[${type}] ${text}`);
}

function addMessage(cssClass, text) {
    const div = document.createElement("div");

    div.className = `msg ${cssClass}`;
    div.textContent = text;

    messages.appendChild(div);
    messages.scrollTop = messages.scrollHeight;
}

function setConnectionState(state) {
    const isConnected = state === "connected";
    const isConnecting = state === "connecting" || state === "reconnecting";

    statusText.textContent = getStatusText(state);
    connectionPill.textContent = getPillText(state);
    connectionPill.className = `connection-pill ${state}`;

    connectButton.disabled = isConnected || isConnecting;
    disconnectButton.disabled = !isConnected && !isConnecting;
    messageInput.disabled = !isConnected;
    sendButton.disabled = !isConnected;
    nameInput.disabled = isConnected || isConnecting;

    if (isConnected) {
        messageInput.focus();
    }
}

function getStatusText(state) {
    if (state === "connected") {
        return "Подключено";
    }

    if (state === "connecting") {
        return "Подключение...";
    }

    if (state === "reconnecting") {
        return "Переподключение...";
    }

    return "Не подключено";
}

function getPillText(state) {
    if (state === "connected") {
        return "Онлайн";
    }

    if (state === "connecting") {
        return "Подключение";
    }

    if (state === "reconnecting") {
        return "Возврат";
    }

    return "Офлайн";
}

function startUsersRefresh() {
    stopUsersRefresh();
    requestUsers(true);

    usersRefreshIntervalId = setInterval(() => {
        requestUsers(true);
    }, 3000);
}

function stopUsersRefresh() {
    if (usersRefreshIntervalId !== null) {
        clearInterval(usersRefreshIntervalId);
        usersRefreshIntervalId = null;
    }

    pendingAutoUsersRequests = 0;
}

function requestUsers(isAutoRequest = true) {
    if (!isSocketOpen()) {
        return;
    }

    if (isAutoRequest) {
        pendingAutoUsersRequests++;
    }

    sendPacket({
        type: "users"
    });
}

function updateUsers(users) {
    usersList.innerHTML = "";
    usersCount.textContent = `${users.length} ${getUsersWord(users.length)}`;

    for (const user of users) {
        const li = document.createElement("li");

        li.textContent = user;

        usersList.appendChild(li);
    }
}

function tryUpdateUsersFromText(text) {
    if (!text) {
        return false;
    }

    const lowerText = text.toLowerCase();
    const looksLikeUsersList =
        lowerText.includes("онлайн") ||
        lowerText.includes("пользовател");

    if (!looksLikeUsersList) {
        return false;
    }

    updateUsersFromUnknownUsersText(text);

    return true;
}

function updateUsersFromUnknownUsersText(text) {
    if (!text) {
        return;
    }

    let usersText = text;
    const colonIndex = text.indexOf(":");

    if (colonIndex !== -1) {
        usersText = text.substring(colonIndex + 1).trim();
    }

    const users = usersText
        .split(/[,;\n]/)
        .map(user => user.trim())
        .filter(user => user.length > 0)
        .filter(user => !user.toLowerCase().includes("онлайн"))
        .filter(user => !user.toLowerCase().includes("пользовател"));

    updateUsers(users);
}

function scheduleReconnect(delay) {
    clearReconnectTimer();

    if (!desiredConnected || manualDisconnect) {
        return;
    }

    const reconnectDelay = delay ?? Math.min(30000, 1000 * 2 ** reconnectAttempt);
    reconnectAttempt++;

    reconnectTimeoutId = setTimeout(() => {
        connect(true);
    }, reconnectDelay);
}

function clearReconnectTimer() {
    if (reconnectTimeoutId !== null) {
        clearTimeout(reconnectTimeoutId);
        reconnectTimeoutId = null;
    }
}

function isSocketOpen() {
    return socket && socket.readyState === WebSocket.OPEN;
}

function isOwnMessage(name) {
    return name && currentUserName && name.toLowerCase() === currentUserName.toLowerCase();
}

function getUsersWord(count) {
    const lastDigit = count % 10;
    const lastTwoDigits = count % 100;

    if (lastDigit === 1 && lastTwoDigits !== 11) {
        return "пользователь";
    }

    if (lastDigit >= 2 && lastDigit <= 4 && (lastTwoDigits < 12 || lastTwoDigits > 14)) {
        return "пользователя";
    }

    return "пользователей";
}

async function registerServiceWorker() {
    if (!("serviceWorker" in navigator)) {
        return;
    }

    try {
        await navigator.serviceWorker.register("/sw.js");
    } catch {
        // Уведомления продолжат работать через Notification API, если service worker недоступен.
    }
}

async function requestNotificationPermission() {
    if (!("Notification" in window) || Notification.permission !== "default") {
        return;
    }

    try {
        await Notification.requestPermission();
    } catch {
        // Браузер может запретить запрос без пользовательского жеста.
    }
}

async function notifyIncomingMessage(title, body) {
    if (!("Notification" in window) || Notification.permission !== "granted") {
        return;
    }

    if (document.visibilityState === "visible" && document.hasFocus()) {
        return;
    }

    const options = {
        body,
        tag: "web-chat-gateway-message",
        renotify: true,
        badge: "/icons/icon-192.svg",
        icon: "/icons/icon-192.svg"
    };

    const registration = await navigator.serviceWorker?.ready.catch(() => null);

    if (registration) {
        registration.showNotification(title, options);
        return;
    }

    new Notification(title, options);
}
