// Server-sent events over POST /sse with the session cookie (EventSource cannot POST). Reconnects with back-off
// whenever the stream ends, fails, or stays silent past the watchdog; the server re-sends the full state
// (bulk-messages, channels, tabs) on every new connection, so nothing has to be replayed here.
// A stream answered by a redirect to "/" means the session is gone: stop and let the caller show the login page.

export type ConnectionState = 'connecting' | 'open' | 'retrying';

export interface SseCallbacks {
    onEvent(event: string, data: string): void;
    onState(state: ConnectionState): void;
    onLoggedOut(url: string): void;
}

const MinRetryMs = 1_000;
const MaxRetryMs = 30_000;
// The server sends a keep-alive comment every 15 s (SSEConnection.KeepAliveMs).
const SilenceLimitMs = 45_000;

export interface SseFrame {
    event: string;
    data: string;
}

/** Feeds text into the SSE line parser; returns the complete frames and keeps the unfinished rest in state. */
export class SseParser {
    private buffer = '';
    private event = 'message';
    private data: string[] = [];

    push(text: string): SseFrame[] {
        const frames: SseFrame[] = [];
        this.buffer += text;
        let newline: number;
        while ((newline = this.buffer.indexOf('\n')) >= 0) {
            let line = this.buffer.slice(0, newline);
            this.buffer = this.buffer.slice(newline + 1);
            if (line.endsWith('\r'))
                line = line.slice(0, -1);

            if (line === '') {
                if (this.data.length > 0)
                    frames.push({ event: this.event, data: this.data.join('\n') });
                this.event = 'message';
                this.data = [];
                continue;
            }

            if (line.startsWith(':'))
                continue;

            const colon = line.indexOf(':');
            const field = colon < 0 ? line : line.slice(0, colon);
            let value = colon < 0 ? '' : line.slice(colon + 1);
            if (value.startsWith(' '))
                value = value.slice(1);

            if (field === 'event')
                this.event = value;
            else if (field === 'data')
                this.data.push(value);
        }

        return frames;
    }
}

export class SseClient {
    private controller: AbortController | null = null;
    private retryDelay = MinRetryMs;
    private retryTimer = 0;
    private watchdogTimer = 0;
    private lastActivity = 0;
    private state: ConnectionState = 'connecting';
    private stopped = false;

    private readonly url: string;
    private readonly callbacks: SseCallbacks;

    constructor(url: string, callbacks: SseCallbacks) {
        this.url = url;
        this.callbacks = callbacks;
    }

    start() {
        // A phone that slept or switched networks often keeps a dead socket; check again when the page comes back.
        document.addEventListener('visibilitychange', () => {
            if (!document.hidden && (this.state !== 'open' || Date.now() - this.lastActivity > SilenceLimitMs / 2))
                this.reconnectNow();
        });
        window.addEventListener('online', () => this.reconnectNow());
        void this.connect();
    }

    private reconnectNow() {
        if (this.stopped)
            return;
        this.retryDelay = MinRetryMs;
        void this.connect();
    }

    private setState(state: ConnectionState) {
        this.state = state;
        this.callbacks.onState(state);
    }

    private touch(controller: AbortController) {
        this.lastActivity = Date.now();
        window.clearTimeout(this.watchdogTimer);
        this.watchdogTimer = window.setTimeout(() => controller.abort(), SilenceLimitMs);
    }

    private async connect(): Promise<void> {
        window.clearTimeout(this.retryTimer);
        this.controller?.abort();
        const controller = new AbortController();
        this.controller = controller;
        this.setState('connecting');

        let loggedOutUrl: string | null = null;
        try {
            const response = await fetch(this.url, {
                method: 'POST',
                headers: { Accept: 'text/event-stream' },
                cache: 'no-store',
                signal: controller.signal,
            });

            const type = response.headers.get('content-type') ?? '';
            if (response.ok && type.startsWith('text/event-stream') && response.body) {
                this.retryDelay = MinRetryMs;
                this.setState('open');
                await this.read(response.body.getReader(), controller);
            } else if (response.redirected && new URL(response.url).pathname === '/') {
                loggedOutUrl = response.url;
            }
        } catch {
            // Network failure, server gone, or aborted by the watchdog: all end up in the retry below.
        }

        window.clearTimeout(this.watchdogTimer);
        if (this.controller !== controller || this.stopped)
            return;
        this.controller = null;

        if (loggedOutUrl !== null) {
            this.stopped = true;
            this.callbacks.onLoggedOut(loggedOutUrl);
            return;
        }

        this.setState('retrying');
        this.retryTimer = window.setTimeout(() => void this.connect(), this.retryDelay);
        this.retryDelay = Math.min(this.retryDelay * 2, MaxRetryMs);
    }

    private async read(reader: ReadableStreamDefaultReader<Uint8Array>, controller: AbortController) {
        const decoder = new TextDecoder();
        const parser = new SseParser();
        this.touch(controller);
        while (true) {
            const { value, done } = await reader.read();
            if (done)
                return;
            this.touch(controller);
            for (const frame of parser.push(decoder.decode(value, { stream: true }))) {
                try {
                    this.callbacks.onEvent(frame.event, frame.data);
                } catch (error) {
                    console.error(error);
                }
            }
        }
    }
}
