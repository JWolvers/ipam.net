// Connects noVNC (vendored under /vendor/novnc) to the server-side WebSocket->TCP VNC bridge.
export async function connect(elementId, wsUrl, password) {
    const { default: RFB } = await import('./vendor/novnc/core/rfb.js');
    const el = document.getElementById(elementId);
    const rfb = new RFB(el, wsUrl, {
        credentials: { password: password || '' }
    });
    rfb.scaleViewport = true;
    window.rfb = rfb;
}
