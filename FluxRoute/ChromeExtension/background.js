const NATIVE_HOST_NAME = "com.fluxroute.youtube_monitor";

let nativePort = null;
let lastDisconnectMessage = "";

function isYouTubeSender(sender) {
    if (!sender || typeof sender.url !== "string") {
        return false;
    }

    try {
        const host = new URL(sender.url).hostname.toLowerCase();
        return host === "youtube.com"
            || host.endsWith(".youtube.com")
            || host === "youtube-nocookie.com"
            || host.endsWith(".youtube-nocookie.com");
    } catch {
        return false;
    }
}

function ensureNativePort() {
    if (nativePort) {
        return true;
    }

    try {
        nativePort = chrome.runtime.connectNative(NATIVE_HOST_NAME);
        nativePort.onMessage.addListener((message) => {
            if (message?.type === "rejected") {
                console.warn("FluxRoute отклонил сообщение YouTube Monitor:", message.reason);
            }
        });

        nativePort.onDisconnect.addListener(() => {
            const error = chrome.runtime.lastError?.message || "Native Messaging отключён";
            lastDisconnectMessage = error;
            nativePort = null;
            console.warn("FluxRoute YouTube Monitor:", error);
        });

        lastDisconnectMessage = "";
        return true;
    } catch (error) {
        lastDisconnectMessage = String(error);
        nativePort = null;
        console.warn("Не удалось подключиться к FluxRoute:", error);
        return false;
    }
}

chrome.runtime.onMessage.addListener((message, sender) => {
    if (message?.type !== "youtube.telemetry" || !isYouTubeSender(sender)) {
        return;
    }

    if (!ensureNativePort()) {
        return;
    }

    try {
        const enrichedMessage = {
            ...message,
            tabId: Number.isInteger(sender.tab?.id) ? sender.tab.id : -1,
            frameId: Number.isInteger(sender.frameId) ? sender.frameId : -1,
            isTopFrame: sender.frameId === 0
        };
        nativePort.postMessage(enrichedMessage);
    } catch (error) {
        console.warn("Не удалось передать телеметрию FluxRoute:", error);
        nativePort = null;
    }
});
