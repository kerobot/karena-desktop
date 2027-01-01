# Phase 1 API contracts (historical record; current implementation)

The current application is browser-first. `IntegrationConsole` serves its UI and authenticated API at `http://127.0.0.1:9879/` and coordinates the local microphone, LLM, MouthSpike, and optional camera capture. `ChatApp` is a comparison-only WPF client. The Phase 1 service contracts below remain current where noted; the Phase 0 records refer to components that are still integrated dependencies.

Local APIs bind to `127.0.0.1` and use bearer-token authentication in the HTTP `Authorization` header. Do not put tokens in URLs or logs. Requests and events use UTF-8; the console writes BOM-free NDJSON to stdout and diagnostics to stderr. Image bytes and audio samples are not logged or written to disk.

## Browser conversation API

The browser UI is served from `/`. It holds `EAR_SPIKE_API_TOKEN` in tab memory and uses authenticated requests:

- `POST /chat` accepts a JSON object with non-empty `text` of at most 4000 characters and returns `204` when accepted.
- `GET /events` streams UTF-8 NDJSON. It has no replay guarantee and allows one active subscriber; a second gets `409`.
- `GET /status` returns conversation state.
- `POST /memory/reset` resets local conversation memory and clears queued events; the browser asks for confirmation before calling it.
- `GET /images/{fileName}` serves only the allowlisted local image names.

The browser memory-reset action backs up `state.json` and any `summaries.jsonl` under the configured memory directory's `backups/<timestamp-id>/`, then resets relationship state, summaries, and in-process short-term history. It retains `personality.txt` and `humidity.json`. Canceling the confirmation does not enter the session. The default directory is `%LOCALAPPDATA%\karena-desktop\memory`; `INTEGRATION_MEMORY_DIR` changes it. Backups and memory data can contain private conversation information and must remain outside the repository.

## Ear events

`IntegrationConsole` captures microphone audio locally, uses 16 kHz mono PCM frames with Silero VAD and Whisper, then writes each non-empty recognition as one Bridge-compatible NDJSON line to stdout and publishes it through authenticated `GET http://127.0.0.1:9879/events`:

```json
{"id":"4a3265f1-bfab-4d15-9c84-ed9f91e829ac","timestamp":"2026-01-01T00:00:00Z","direction":"ear","text":"カレナ、こんにちは"}
```

`id` is a new UUID and `timestamp` is the UTC recognition time. Each event is a UTF-8 JSON object per line. The console accepts non-empty `ear` events within 60 seconds and suppresses duplicate IDs. Speech segments are held in memory only and capped at 60 seconds; VAD closes them on silence or at that maximum. In bridge mode, stdout is reserved for the bridge's UTF-8 NDJSON transport; logs remain on stderr. The built-in Japanese Whisper prompt contains the wake word; `INTEGRATION_WHISPER_PROMPT` appends local terms to it. Text containing the wake word starts conversation mode; during the configured timeout (default 30 seconds; `CONVERSATION_TIMEOUT_SECONDS`, 1–86400), later utterances do not need it. Successful spoken responses reset the timeout. `Ctrl+Shift+F9` globally toggles microphone mute; if unavailable, press `M` while the console is focused.

Errors: `401` missing/invalid token; `409` another event-stream client is already connected.

## Mouth API

Run `dotnet run --project MouthSpike -c Release -- --serve`. MouthSpike binds to `127.0.0.1:9878`; set `MOUTH_SPIKE_API_TOKEN` and `IRODORI_TTS_TOKEN` in its process environment. The underlying Irodori endpoint must also be loopback and accept bearer-token authentication. Recommended deployment selects the official route explicitly with `IRODORI_TTS_API_MODE=official`, `IRODORI_TTS_URL=http://127.0.0.1:8088/`, `IRODORI_TTS_MODEL=irodori-tts`, and `IRODORI_TTS_VOICE=karena`. The client calls `POST /v1/audio/speech` and sends voice name `karena`; server-side voice file naming/location is not defined by this repository and must be checked against the selected server release. This is a recommended configuration, not the program fallback: when the mode variable is unset, code selects Rust/native at `http://127.0.0.1:9880/`. The repository does not include official-server source or a server executable, so its launch command/options cannot be verified here; follow the trusted server distribution's own version-specific instructions. Startup logs show the selected API mode and resolved synthesis values, not the token.

Historical native-mode reference-audio behavior: fixed-seed requests may use the local reference file at `%LOCALAPPDATA%\karena-desktop\reference.wav`, or the absolute path configured by `IRODORI_TTS_REFERENCE_AUDIO`. The native payload sends `reference_audio` and omits `voice_caption`; `style_caption` remains active. A missing file fails synthesis with `503`. Set `IRODORI_TTS_REFERENCE_AUDIO=none` to explicitly disable the local reference in native mode. The official route ignores this native-only setting and selects voice audio on the server. Random-seed native requests do not use the local reference. The `referenceAudio` log field is boolean, not a path.

### `GET /status`

Returns `200 application/json` with `Cache-Control: no-store`:

```json
{"isSpeaking":true,"expiresAt":"2026-01-01T00:00:01Z","historySince":"2025-12-31T23:59:00Z","intervals":[{"start":"2026-01-01T00:00:00Z","end":"2026-01-01T00:00:01Z"}],"isPlaybackActive":true,"playbackLevel":0.42}
```

`intervals` records recent guard intervals (at most two minutes and 4096 intervals); `historySince` is the earliest time for which this response has complete history. The guard remains active throughout actual playback and for `MOUTH_GUARD_TAIL_MS` after playback (default 1500 ms). During playback, the expiry is renewed and the console polls status. The expiry remains finite if the mouth process stops. The ear rejects any segment overlapping an interval, or beginning before `historySince`. When status is unavailable, the ear normally drops segments. After a confirmed connection refusal and a previously valid status, it resumes only for segments beginning after both the last observed expiry and 60 seconds after the first refusal. Without a prior valid status it waits for the service to become available.

`playbackLevel` is the peak sample magnitude over approximately the latest 100 ms of audio, from `0.0` to `1.0`; it is `0` when playback is inactive. `isPlaybackActive` indicates actual audio playback, while `isSpeaking` includes the guard tail.

### `POST /speak`

Authenticated JSON request, maximum 16 KiB:

```json
{"id":"4a3265f1-bfab-4d15-9c84-ed9f91e829ac","timestamp":"2026-01-01T00:00:00Z","text":"こんにちは"}
```

The body must contain a non-empty UUID, text of at most 4096 characters, and a timestamp within 60 seconds of server time. Optional `voiceCaption` and `styleCaption` must be nonempty and at most 4096 characters each. Optional `seed` is an unsigned 64-bit integer; `randomSeed: true` requests a newly generated seed and cannot be combined with `seed`. The current generic source defaults are voice caption `自然な声。`, style caption `自然に話す。`, and fixed seed `42`; explicit request values take precedence. Direct MouthSpike environment variables `IRODORI_TTS_VOICE_CAPTION`, `IRODORI_TTS_STYLE_CAPTION`, and `IRODORI_TTS_SEED` override those defaults. For `IntegrationConsole`, use `INTEGRATION_VOICE_CAPTION`, `INTEGRATION_STYLE_CAPTION`, and `INTEGRATION_VOICE_SEED`; memory-enabled style selection from `humidity.json` takes precedence over `INTEGRATION_STYLE_CAPTION`, which is the fallback when memory is disabled. `INTEGRATION_VOICE_MODE=random` requests a generated per-utterance seed. Do not put personal settings or secrets in this shared guide or in captions. The same ID is accepted at most once during the freshness window. A normal JSON request waits for synthesis and playback:

```json
{"id":"4a3265f1-bfab-4d15-9c84-ed9f91e829ac","synthesisMs":420.5,"playbackMs":860.1,"seed":42,"voiceCaption":"自然な声。","styleCaption":"自然に話す。","firstPlaybackStartedAt":"2026-01-01T00:00:00.250Z"}
```

The response contains the **resolved values actually used for synthesis** (including configured defaults and generated random seeds). `voiceCaption` is empty when native reference audio replaces it. `firstPlaybackStartedAt` is a nullable `DateTimeOffset`: it is the recorded start time when playback began, or JSON `null` when no playback start was recorded. The console displays resolved values as Unicode-escaped JSON in its `[mouth]` log line.

Errors: `400` malformed, empty, or stale request; `401` authentication failure; `409` duplicate ID; `413` oversized request; `503` synthesis or playback failure. Status and speech responses are not cached. The service logs synthesis/playback transitions and the expiring speech guard, never tokens.

#### Sentence-streaming `POST /speak`

The integration streams finalized sentences in one authenticated request using `Content-Type: application/x-ndjson`. The first line is the usual `SpeakRequest` JSON object and contains the first sentence plus the voice settings. Each following line is a JSON string containing one sentence. End-of-request-body marks utterance completion. Example shape:

```ndjson
{"id":"4a3265f1-bfab-4d15-9c84-ed9f91e829ac","timestamp":"2026-01-01T00:00:00Z","text":"First sentence.","voiceCaption":"<local setting>","styleCaption":"<local setting>","seed":42}
"Second sentence."
```

MouthSpike uses the first line's settings for all sentence chunks, begins playback as soon as possible, and synthesizes one following sentence ahead. The total utterance is limited to 4096 characters and the stream has a three-minute timeout. A failure stops further sentence input; already accepted speech may finish playing while the response returns an error. Ordinary `application/json` requests remain supported. Brain streaming is enabled by default; `INTEGRATION_BRAIN_STREAMING=0` disables it. Mouth playback chunking is enabled by default; `MOUTH_SPIKE_SENTENCE_STREAMING=0` disables it. The API response includes resolved settings and timings after playback.

Voice-setting precedence differs by entry point. For MouthSpike direct CLI, CLI values override its `IRODORI_TTS_*` environment settings and application defaults; for `/speak`, request values override the MouthSpike environment and defaults. `IntegrationConsole` sends its own resolved values using `INTEGRATION_VOICE_CAPTION`, `INTEGRATION_VOICE_SEED`, and `INTEGRATION_STYLE_CAPTION`; when memory is enabled the active `humidity.json` style overrides the style environment setting, and when memory is disabled that setting is the fallback.

## Eye API

The existing `EyeSpike` service binds only to `127.0.0.1:9877`. With the camera explicitly enabled in its UI, authenticated `POST /capture` returns one `image/jpeg`. Headers `X-Image-Width`, `X-Image-Height`, and `X-Capture-Ms` report resolution and capture time. The console's `--capture-eye` command logs these values and round-trip latency, but does not save, display, or log the image.

Errors: `401` missing/invalid token; `409` camera disabled or busy; `503` capture failure/cancellation. Responses use `Cache-Control: no-store`; CORS is not enabled.

## Bridge transport

`IntegrationConsole --bridge` uses `BridgeSession` over stdin/stdout. Connect these streams to the already authenticated/host-verified SSH process for the bridge endpoint. BridgeSession enforces direction, ±60-second freshness, duplicate suppression, and its configured single-instance lock. Do not connect logs to the protocol stream.

## Hardware-free tests

```sh
dotnet test IntegrationConsole.Tests -c Release
dotnet test MouthSpike.Tests -c Release
```
