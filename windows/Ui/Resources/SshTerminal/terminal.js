// SPDX-License-Identifier: GPL-3.0-only
(() => {
    "use strict";
    const wire = window.chrome?.webview;
    if (!wire || typeof window.Terminal !== "function") return;
    const maxBytes = 16 * 1024;
    const maxBase64 = 4 * Math.ceil(maxBytes / 3);
    const container = document.getElementById("terminal");
    const encoder = new TextEncoder();
    const decoder = new TextDecoder("utf-8", { fatal: false });
    let nonce = null, lastSequence = 0, pending = false;
    let currentFontSize = 14;
    for (const name of ["drop", "dragover"]) {
        document.addEventListener(name, event => {
            event.preventDefault();
            event.stopImmediatePropagation();
        }, true);
    }
    const terminal = new window.Terminal({
        cols: 80, rows: 24, scrollback: 5000,
        allowProposedApi: false,
        linkHandler: { activate() {}, hover() {}, leave() {}, allowNonHttpProtocols: false },
        fontFamily: '"Cascadia Mono", Consolas, monospace',
        fontSize: currentFontSize,
        lineHeight: 1.15,
        theme: {
            background: "#0A1215", foreground: "#E1E9EC",
            cursor: "#7DDBC9", cursorAccent: "#0A1215",
            selectionBackground: "#005044", selectionForeground: "#A4F2E2",
            black: "#263338", red: "#F3969F", green: "#7DDBC9", yellow: "#E2C87E",
            blue: "#91B9F1", magenta: "#C8A6E4", cyan: "#7DCDE0", white: "#B9C9CE",
            brightBlack: "#82979F", brightRed: "#FFBAC0", brightGreen: "#A4F2E2",
            brightYellow: "#FCE29C", brightBlue: "#BCD7FF", brightMagenta: "#E5C8FF",
            brightCyan: "#A4E8F2", brightWhite: "#F3F7F8"
        }
    });
    terminal.parser.registerOscHandler(52, () => true); // block remote clipboard requests
    terminal.parser.registerOscHandler(8, () => true);  // block remote hyperlink registration
    terminal.open(container);
    terminal.focus();

    function emit(kind, fields) {
        if (nonce !== null) wire.postMessage({ v: 1, kind, nonce, ...fields });
    }
    function bytesToBase64(bytes) {
        let raw = "";
        for (const b of bytes) raw += String.fromCharCode(b);
        return btoa(raw);
    }
    function base64ToBytes(b64) {
        const raw = atob(b64);
        return Uint8Array.from(raw, ch => ch.charCodeAt(0));
    }
    function send(bytes) {
        if (nonce === null || bytes.length === 0) return;
        for (let offset = 0; offset < bytes.length; offset += maxBytes) {
            const chunk = bytes.subarray(offset, Math.min(bytes.length, offset + maxBytes));
            emit("input", { data: bytesToBase64(chunk) });
        }
    }
    function copySelection() {
        if (!terminal.hasSelection()) return;
        const text = terminal.getSelection();
        if (!text) return;
        const bytes = encoder.encode(text);
        if (bytes.length > 0 && bytes.length <= maxBytes) {
            emit("copy", { data: bytesToBase64(bytes) });
        } else if (bytes.length > maxBytes) {
            emit("copy", { data: bytesToBase64(bytes.subarray(0, maxBytes)) });
        }
    }
    function fitTerminal() {
        const screen = container.querySelector(".xterm-screen");
        if (!screen || screen.offsetWidth === 0 || screen.offsetHeight === 0) return;
        const cellWidth = screen.offsetWidth / terminal.cols, cellHeight = screen.offsetHeight / terminal.rows;
        const cols = Math.max(1, Math.min(500, Math.floor((container.clientWidth - 16) / cellWidth)));
        const rows = Math.max(1, Math.min(300, Math.floor((container.clientHeight - 16) / cellHeight)));
        if (cols !== terminal.cols || rows !== terminal.rows) terminal.resize(cols, rows);
    }
    function applyFontSize(size, notifyHost) {
        const clamped = Math.max(10, Math.min(24, Math.round(size)));
        if (clamped === currentFontSize) return;
        currentFontSize = clamped;
        terminal.options.fontSize = clamped;
        requestAnimationFrame(fitTerminal);
        if (notifyHost) emit("font_size", { size: clamped });
    }

    terminal.attachCustomKeyEventHandler(event => {
        if (event.type !== "keydown") return true;
        const ctrl = event.ctrlKey && !event.altKey && !event.metaKey;
        if (ctrl && event.shiftKey && event.code === "KeyC") {
            copySelection();
            return false;
        }
        if (ctrl && !event.shiftKey && event.code === "Insert") {
            copySelection();
            return false;
        }
        if (ctrl && event.shiftKey && event.code === "KeyV") {
            emit("paste_request", {});
            return false;
        }
        if (!event.ctrlKey && !event.altKey && event.shiftKey && event.code === "Insert") {
            emit("paste_request", {});
            return false;
        }
        if (ctrl && (event.key === "=" || event.key === "+")) {
            event.preventDefault();
            applyFontSize(currentFontSize + 1, true);
            return false;
        }
        if (ctrl && event.key === "-") {
            event.preventDefault();
            applyFontSize(currentFontSize - 1, true);
            return false;
        }
        if (ctrl && event.key === "0") {
            event.preventDefault();
            applyFontSize(14, true);
            return false;
        }
        return true;
    });

    container.addEventListener("wheel", event => {
        if (!event.ctrlKey) return;
        event.preventDefault();
        applyFontSize(currentFontSize + (event.deltaY < 0 ? 1 : -1), true);
    }, { passive: false });

    container.addEventListener("contextmenu", event => {
        event.preventDefault();
        emit("context_menu", { hasSelection: terminal.hasSelection() });
    });

    terminal.onData(value => send(encoder.encode(value)));
    terminal.onBinary(value => {
        const bytes = new Uint8Array(value.length);
        for (let i = 0; i < value.length; i++) {
            const code = value.charCodeAt(i);
            if (code > 255) return;
            bytes[i] = code;
        }
        send(bytes);
    });
    terminal.onResize(size => emit("resize", { cols: size.cols, rows: size.rows }));

    function exact(value, fields) {
        return value !== null && typeof value === "object" && !Array.isArray(value) &&
            Object.keys(value).length === fields.length &&
            fields.every(key => Object.prototype.hasOwnProperty.call(value, key));
    }
    wire.addEventListener("message", event => {
        const msg = event.data;
        if (!msg || msg.v !== 1) return;
        if (nonce === null && exact(msg, ["v", "kind", "nonce"]) &&
            msg.kind === "hello" && typeof msg.nonce === "string" && /^[0-9A-F]{32}$/.test(msg.nonce)) {
            nonce = msg.nonce;
            emit("ready", {});
            emit("resize", { cols: terminal.cols, rows: terminal.rows });
            return;
        }
        if (nonce === null || msg.nonce !== nonce) return;
        if (msg.kind === "copy_request" && exact(msg, ["v", "kind", "nonce"])) {
            copySelection();
            return;
        }
        if (msg.kind === "select_all" && exact(msg, ["v", "kind", "nonce"])) {
            terminal.selectAll();
            return;
        }
        if (msg.kind === "clear" && exact(msg, ["v", "kind", "nonce"])) {
            terminal.clear();
            return;
        }
        if (msg.kind === "set_font_size" && exact(msg, ["v", "kind", "nonce", "size"]) && Number.isInteger(msg.size)) {
            applyFontSize(msg.size, false);
            return;
        }
        if (msg.kind === "paste" && exact(msg, ["v", "kind", "nonce", "data"]) &&
            typeof msg.data === "string" && msg.data.length > 0 && msg.data.length <= maxBase64) {
            try {
                const rawBytes = base64ToBytes(msg.data);
                let text = decoder.decode(rawBytes).replace(/\r\n/g, "\r").replace(/\n/g, "\r");
                if (terminal.modes && terminal.modes.bracketedPasteMode) {
                    text = "\x1b[200~" + text + "\x1b[201~";
                }
                send(encoder.encode(text));
            } catch { }
            return;
        }
        if (pending || msg.kind !== "output" ||
            !exact(msg, ["v", "kind", "nonce", "seq", "data"]) ||
            !Number.isInteger(msg.seq) || msg.seq !== lastSequence + 1 ||
            typeof msg.data !== "string" || msg.data.length === 0 || msg.data.length > maxBase64)
            return;
        let raw;
        try { raw = atob(msg.data); } catch { return; }
        if (!raw.length || raw.length > maxBytes || btoa(raw) !== msg.data) return;
        const bytes = Uint8Array.from(raw, ch => ch.charCodeAt(0));
        pending = true;
        lastSequence = msg.seq;
        terminal.write(bytes, () => {
            pending = false;
            emit("ack", { seq: msg.seq });
        });
    });

    const observer = new ResizeObserver(fitTerminal);
    observer.observe(container);
})();
