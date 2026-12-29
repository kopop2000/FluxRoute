(() => {
    "use strict";

    const SAMPLE_INTERVAL_MS = 1000;
    const VIDEO_SELECTOR = "video.html5-main-video, video";

    let activeVideo = null;
    let activeVideoId = "";
    let activeVideoHandlers = null;
    let sessionId = "";
    let sessionStartedAt = 0;
    let startupDelayMs = null;
    let startupWasAlreadyComplete = false;
    let stallStartedAt = 0;
    let stallCount = 0;
    let totalStallMilliseconds = 0;
    let playbackErrorCount = 0;
    let segmentBytesSinceSample = 0;
    let segmentWindowStartMillisecondsSinceSample = null;
    let segmentWindowEndMillisecondsSinceSample = null;
    let segmentCountSinceSample = 0;
    let segmentSizesVisibleSinceSample = false;
    let transportProtocol = "unknown";

    function createSessionId() {
        if (globalThis.crypto?.randomUUID) {
            return globalThis.crypto.randomUUID();
        }

        return "xxxxxxxx-xxxx-4xxx-yxxx-xxxxxxxxxxxx".replace(/[xy]/g, (character) => {
            const random = Math.random() * 16 | 0;
            const value = character === "x" ? random : (random & 0x3 | 0x8);
            return value.toString(16);
        });
    }

    function getVideoId() {
        try {
            const url = new URL(location.href);
            const queryId = url.searchParams.get("v");
            if (queryId) {
                return queryId;
            }

            const pathMatch = url.pathname.match(/\/(?:shorts|live|embed)\/([^/?]+)/i);
            return pathMatch?.[1] || "unknown";
        } catch {
            return "unknown";
        }
    }

    function finiteNumber(value, fallback = 0) {
        return Number.isFinite(value) ? value : fallback;
    }

    function getBufferedAhead(video) {
        const currentTime = finiteNumber(video.currentTime);
        let bufferedAhead = 0;

        try {
            for (let index = 0; index < video.buffered.length; index += 1) {
                const start = video.buffered.start(index);
                const end = video.buffered.end(index);
                if (start <= currentTime + 0.15 && end >= currentTime - 0.15) {
                    bufferedAhead = Math.max(bufferedAhead, end - currentTime);
                }
            }
        } catch {
            // Во время смены источника браузер может сбросить TimeRanges между чтениями.
        }

        return Math.max(0, finiteNumber(bufferedAhead));
    }

    function closeActiveStall(now = Date.now()) {
        if (stallStartedAt <= 0) {
            return;
        }

        totalStallMilliseconds += Math.max(0, now - stallStartedAt);
        stallStartedAt = 0;
    }

    function beginStall() {
        if (!activeVideo || activeVideo.paused || activeVideo.ended || stallStartedAt > 0) {
            return;
        }

        stallStartedAt = Date.now();
        stallCount += 1;
    }

    function detachActiveVideo() {
        if (activeVideo && activeVideoHandlers) {
            for (const [eventName, handler] of Object.entries(activeVideoHandlers)) {
                activeVideo.removeEventListener(eventName, handler);
            }
        }

        closeActiveStall();
        activeVideoHandlers = null;
    }

    function attachVideo(video, videoId) {
        detachActiveVideo();
        activeVideo = video;
        activeVideoId = videoId;
        sessionId = createSessionId();
        sessionStartedAt = Date.now();
        stallStartedAt = 0;
        stallCount = 0;
        totalStallMilliseconds = 0;
        playbackErrorCount = 0;
        startupDelayMs = null;
        startupWasAlreadyComplete = video.readyState >= HTMLMediaElement.HAVE_FUTURE_DATA
            && !video.paused
            && video.currentTime > 0.1;
        segmentBytesSinceSample = 0;
        segmentWindowStartMillisecondsSinceSample = null;
        segmentWindowEndMillisecondsSinceSample = null;
        segmentCountSinceSample = 0;
        segmentSizesVisibleSinceSample = false;
        transportProtocol = "unknown";

        activeVideoHandlers = {
            waiting: beginStall,
            stalled: beginStall,
            playing: () => {
                closeActiveStall();
                if (!startupWasAlreadyComplete && startupDelayMs === null) {
                    startupDelayMs = Math.max(0, Date.now() - sessionStartedAt);
                }
            },
            pause: () => closeActiveStall(),
            ended: () => closeActiveStall(),
            error: () => {
                playbackErrorCount += 1;
                closeActiveStall();
            }
        };

        for (const [eventName, handler] of Object.entries(activeVideoHandlers)) {
            video.addEventListener(eventName, handler);
        }
    }

    function observeGoogleVideoResource(entry) {
        try {
            const resourceUrl = new URL(entry.name);
            const host = resourceUrl.hostname.toLowerCase();
            const isGoogleVideo = host === "googlevideo.com" || host.endsWith(".googlevideo.com");
            if (!isGoogleVideo || !resourceUrl.pathname.includes("/videoplayback")) {
                return;
            }

            if (sessionStartedAt > 0
                && performance.timeOrigin + entry.startTime < sessionStartedAt) {
                return;
            }

            segmentCountSinceSample += 1;

            // Resource Timing может скрывать размеры cross-origin ресурсов без Timing-Allow-Origin.
            // Нулевые значения не трактуем как нулевой трафик: в таком случае поле останется null.
            // В первую очередь используем размер тела. transferSize оставляем запасным вариантом:
            // он может включать заголовки. Скрытый cross-origin размер остаётся null, а не нулём.
            const visibleBytes = entry.encodedBodySize > 0
                ? entry.encodedBodySize
                : entry.transferSize > 0
                    ? entry.transferSize
                    : 0;

            const transferStart = Number.isFinite(entry.responseStart) && entry.responseStart > 0
                ? entry.responseStart
                : entry.startTime;
            const transferEnd = Number.isFinite(entry.responseEnd) && entry.responseEnd > transferStart
                ? entry.responseEnd
                : entry.startTime + entry.duration;

            if (visibleBytes > 0
                && Number.isFinite(transferStart)
                && Number.isFinite(transferEnd)
                && transferEnd > transferStart) {
                segmentBytesSinceSample += visibleBytes;
                segmentWindowStartMillisecondsSinceSample =
                    segmentWindowStartMillisecondsSinceSample === null
                        ? transferStart
                        : Math.min(segmentWindowStartMillisecondsSinceSample, transferStart);
                segmentWindowEndMillisecondsSinceSample =
                    segmentWindowEndMillisecondsSinceSample === null
                        ? transferEnd
                        : Math.max(segmentWindowEndMillisecondsSinceSample, transferEnd);
                segmentSizesVisibleSinceSample = true;
            }

            if (typeof entry.nextHopProtocol === "string" && entry.nextHopProtocol.length > 0) {
                transportProtocol = entry.nextHopProtocol.slice(0, 24);
            }
        } catch {
            // Некорректная запись Resource Timing не должна останавливать мониторинг плеера.
        }
    }

    function startResourceObserver() {
        if (typeof PerformanceObserver === "undefined") {
            return;
        }

        try {
            const observer = new PerformanceObserver((list) => {
                for (const entry of list.getEntries()) {
                    observeGoogleVideoResource(entry);
                }
            });
            observer.observe({ type: "resource", buffered: true });
        } catch {
            // Старые версии браузера могут не поддерживать buffered Resource Timing.
        }
    }

    function getPlaybackCounters(video) {
        try {
            if (typeof video.getVideoPlaybackQuality === "function") {
                const quality = video.getVideoPlaybackQuality();
                return {
                    totalFrames: Math.max(0, finiteNumber(quality.totalVideoFrames)),
                    droppedFrames: Math.max(0, finiteNumber(quality.droppedVideoFrames))
                };
            }
        } catch {
            // Используем legacy-счётчики ниже.
        }

        return {
            totalFrames: Math.max(0, finiteNumber(video.webkitDecodedFrameCount)),
            droppedFrames: Math.max(0, finiteNumber(video.webkitDroppedFrameCount))
        };
    }

    function sendTelemetry() {
        const video = document.querySelector(VIDEO_SELECTOR);
        const videoId = getVideoId();

        if (!video) {
            detachActiveVideo();
            activeVideo = null;
            activeVideoId = "";
            sessionId = "";
            return;
        }

        if (video !== activeVideo || videoId !== activeVideoId) {
            attachVideo(video, videoId);
        }

        const segmentWindowDurationMilliseconds =
            segmentWindowStartMillisecondsSinceSample !== null
            && segmentWindowEndMillisecondsSinceSample !== null
            ? segmentWindowEndMillisecondsSinceSample - segmentWindowStartMillisecondsSinceSample
            : 0;
        const segmentBytesPerSecond = segmentSizesVisibleSinceSample
            && segmentWindowDurationMilliseconds > 0
            ? segmentBytesSinceSample / (segmentWindowDurationMilliseconds / 1000)
            : null;
        const counters = getPlaybackCounters(video);
        const activeStallMilliseconds = stallStartedAt > 0
            ? Math.max(0, Date.now() - stallStartedAt)
            : 0;

        const telemetry = {
            type: "youtube.telemetry",
            schemaVersion: 1,
            sessionId,
            videoId: activeVideoId || "unknown",
            videoTitle: (document.title || "").replace(/\s+-\s+YouTube$/, "").slice(0, 256),
            sampledAtUnixMs: Date.now(),
            isVisible: document.visibilityState === 'visible',
            hasFocus: document.hasFocus(),
            currentTimeSeconds: Math.max(0, finiteNumber(video.currentTime)),
            durationSeconds: Math.max(0, finiteNumber(video.duration)),
            bufferedAheadSeconds: getBufferedAhead(video),
            readyState: video.readyState,
            networkState: video.networkState,
            isPaused: Boolean(video.paused),
            isEnded: Boolean(video.ended),
            playbackRate: Math.max(0, finiteNumber(video.playbackRate, 1)),
            videoWidth: Math.max(0, finiteNumber(video.videoWidth)),
            videoHeight: Math.max(0, finiteNumber(video.videoHeight)),
            droppedVideoFrames: counters.droppedFrames,
            totalVideoFrames: counters.totalFrames,
            stallCount,
            rebufferingSeconds: (totalStallMilliseconds + activeStallMilliseconds) / 1000,
            startupDelayMilliseconds: startupDelayMs,
            playbackErrorCount,
            segmentBytesPerSecond,
            segmentCount: segmentCountSinceSample,
            transportProtocol
        };

        try {
            chrome.runtime.sendMessage(telemetry, () => {
                // Чтение lastError предотвращает предупреждение Chrome, если background worker
                // успел остановиться между отправкой и обработкой сообщения.
                void chrome.runtime.lastError;
            });
        } catch {
            // Перезапуск service worker не должен прерывать наблюдение за видео.
        }

        segmentBytesSinceSample = 0;
        segmentWindowStartMillisecondsSinceSample = null;
        segmentWindowEndMillisecondsSinceSample = null;
        segmentCountSinceSample = 0;
        segmentSizesVisibleSinceSample = false;
    }

    startResourceObserver();
    window.setInterval(sendTelemetry, SAMPLE_INTERVAL_MS);
})();
