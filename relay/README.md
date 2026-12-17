# claude-skydive gesture relay

A Cloudflare Worker with one Durable Object per room. It lets the machine with the webcam reach the
machine being controlled when neither can reach the other directly. Setup and security are in
`../docs/gestures.md`.

- **Deploy from git:** in Cloudflare, use Workers & Pages > Import a repository, with root directory
  `relay`.
- **Deploy by hand:** `npm install && npx wrangler deploy`.
- **Run it locally** (the tests do this): `npx wrangler dev --port 8787`.

Its protocol: `GET /room/<32 hex>?role=sender|receiver[&token=...]` upgrades to a WebSocket.
- Binary messages pass to the other role.
- Text messages are the relay's own news: `{"peer":"joined"|"present"|"absent"|"left"}`.
- A new connection of the same role replaces the old one.
- Messages over 64 KB are refused.
