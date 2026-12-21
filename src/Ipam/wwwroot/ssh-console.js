// SSH terminal glue: xterm.js (vendored under /vendor/xterm) in the browser, talking to the
// server-side /ws/ssh bridge. The credentials are sent as the first websocket message and are
// used by the server in-memory for this session only — never persisted server-side.
export async function connect(elementId, wsUrl, creds) {
    await import('./vendor/xterm/xterm.js');
    await import('./vendor/xterm/addon-fit.js');
    const { Terminal, FitAddon } = window;

    const term = new Terminal({ cursorBlink: true, fontSize: 14, allowProposedApi: true });
    const fit = new FitAddon();
    term.loadAddon(fit);
    term.open(document.getElementById(elementId));
    fit.fit();

    const ws = new WebSocket(wsUrl);
    ws.binaryType = 'arraybuffer';
    ws.onopen = () => ws.send(JSON.stringify(creds));
    ws.onmessage = (ev) => {
        if (typeof ev.data === 'string') {
            term.write('\r\n\x1b[31m' + ev.data + '\x1b[0m\r\n'); // server-side error text
        } else {
            term.write(new Uint8Array(ev.data));
        }
    };
    ws.onclose = () => term.write('\r\n\x1b[31m[disconnected]\x1b[0m\r\n');
    ws.onerror = () => term.write('\r\n\x1b[31m[connection error]\x1b[0m\r\n');
    term.onData(d => { if (ws.readyState === WebSocket.OPEN) ws.send(new TextEncoder().encode(d)); });
    term.onResize(({ cols, rows }) => { if (ws.readyState === WebSocket.OPEN) ws.send(JSON.stringify({ resize: { cols, rows } })); });
    window.addEventListener('resize', () => fit.fit());
    window.sshTerm = { term, ws };
    return term;
}

export function disconnect() {
    if (window.sshTerm) {
        try { window.sshTerm.ws.close(); } catch (e) { }
        try { window.sshTerm.term.dispose(); } catch (e) { }
        window.sshTerm = null;
    }
}
