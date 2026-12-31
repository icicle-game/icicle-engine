// The connections of a game for several players, over the WebSocket that the browser has, in a page as in a worker. Only such a
// game is published with this file.

// A server cannot be made to wait here, so one that sends more than this ahead of the game is cut off.
const MOST_BYTES = 64 << 20;

let last = 0;
const connections = new Map(); // id -> { socket, messages, bytes, problem }

export function connectionOpen(url) {
  const line = { socket: null, messages: [], bytes: 0, problem: null };
  connections.set(++last, line);
  try {
    line.socket = new WebSocket(url);
  } catch (error) {
    // A page that came over https may open only wss.
    line.problem = String(error?.message ?? error);
    return last;
  }
  const { socket } = line;
  let opened = false;
  socket.binaryType = "arraybuffer";
  socket.onopen = () => { opened = true; };
  socket.onmessage = ({ data }) => {
    const message = typeof data === "string" ? new TextEncoder().encode(data) : new Uint8Array(data);
    line.bytes += message.length;
    if (line.bytes <= MOST_BYTES) line.messages.push(message);
    else {
      line.problem = "it sends more than the game takes";
      socket.close();
    }
  };
  socket.onclose = ({ code, wasClean }) => {
    // The browser tells no page more of the network than the code.
    if (!wasClean) line.problem ??= opened ? `the browser lost it, code ${code}` : "the browser could not connect";
  };
  return last;
}

/** 0 while it opens, 1 when it is open, 2 when it is closed and all that had come was taken. */
export function connectionState(id) {
  const { socket, messages } = connections.get(id);
  if (!socket) return 2;
  if (socket.readyState === WebSocket.CONNECTING) return 0;
  return socket.readyState === WebSocket.CLOSED && messages.length === 0 ? 2 : 1;
}

export function connectionProblem(id) {
  return connections.get(id).problem;
}

export function connectionSend(id, bytes) {
  const { socket } = connections.get(id);
  // A copy, for the memory of a game with threads is shared, which a socket does not take.
  if (socket?.readyState === WebSocket.OPEN) socket.send(bytes.slice());
}

export function connectionTake(id) {
  const line = connections.get(id);
  const message = line.messages.shift();
  if (!message) return null;
  line.bytes -= message.length;
  return message;
}

/** What was sent before still goes out. */
export function connectionClose(id) {
  const { socket } = connections.get(id);
  connections.delete(id);
  if (!socket) return;
  socket.onmessage = null;
  socket.close();
}
