// claude-skydive gesture relay: lets the machine with the webcam (sender) reach the machine being
// controlled (receiver) when neither can reach the other directly. Both connect OUT to this Worker
// over WebSockets; a Durable Object per room passes binary messages from one to the other.
//
// It never sees a gesture: messages are encrypted end to end (AES-256-GCM) with a key derived from the
// pairing code on the two machines. The room name is derived from that same slow key, so it does not
// reveal the code. Optional: set the RELAY_TOKEN secret to refuse connections without it.

const ROOM = /^\/room\/([0-9a-f]{32})$/;
const MAX_MESSAGE = 64 * 1024;

export default {
  async fetch(request, env) {
    const url = new URL(request.url);
    if (url.pathname === "/") return new Response("claude-skydive gesture relay\n", { headers: { "content-type": "text/plain" } });
    const m = url.pathname.match(ROOM);
    if (!m) return new Response("not found\n", { status: 404 });
    if (request.headers.get("Upgrade") !== "websocket") return new Response("expected a websocket\n", { status: 426 });
    if (env.RELAY_TOKEN && url.searchParams.get("token") !== env.RELAY_TOKEN) return new Response("forbidden\n", { status: 403 });
    const role = url.searchParams.get("role");
    if (role !== "sender" && role !== "receiver") return new Response("role is sender or receiver\n", { status: 400 });
    return env.ROOMS.get(env.ROOMS.idFromName(m[1])).fetch(request);
  },
};

const other = (role) => (role === "sender" ? "receiver" : "sender");

export class Room {
  constructor(state) {
    this.state = state;
  }

  async fetch(request) {
    const role = new URL(request.url).searchParams.get("role");
    // One of each: a new connection replaces the old one (a restarted daemon, a reconnect).
    for (const old of this.state.getWebSockets(role)) {
      try { old.close(4000, "replaced"); } catch {}
    }
    const [client, server] = Object.values(new WebSocketPair());
    this.state.acceptWebSocket(server, [role]);
    const peers = this.state.getWebSockets(other(role)).filter((p) => p.readyState === 1);
    for (const p of peers) p.send(JSON.stringify({ peer: "joined", role }));
    server.send(JSON.stringify({ peer: peers.length ? "present" : "absent", role: other(role) }));
    return new Response(null, { status: 101, webSocket: client });
  }

  webSocketMessage(ws, message) {
    if (typeof message === "string") return; // only the relay speaks in text
    if (message.byteLength > MAX_MESSAGE) { ws.close(1009, "message too big"); return; }
    const [role] = this.state.getTags(ws);
    for (const p of this.state.getWebSockets(other(role))) {
      try { p.send(message); } catch {}
    }
  }

  webSocketClose(ws) {
    const [role] = this.state.getTags(ws);
    for (const p of this.state.getWebSockets(other(role))) {
      try { p.send(JSON.stringify({ peer: "left", role })); } catch {}
    }
  }

  webSocketError(ws) {
    this.webSocketClose(ws);
  }
}
