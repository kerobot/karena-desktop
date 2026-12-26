# Phase 1 local API and event contracts

All local HTTP services bind to `127.0.0.1` and require bearer-token authentication in the HTTP Authorization header. Do not put tokens in URLs or logs. Requests and events use UTF-8; the console writes BOM-free NDJSON to stdout and timestamped, color-coded diagnostics to stderr. Image bytes and audio samples are never logged or written to disk.

## Ear events

`IntegrationConsole` captures microphone audio locally, uses 16 kHz mono PCM frames with Silero VAD and Whisper, then writes each non-empty recognition as one Bridge-compatible NDJSON line to stdout and publishes it through authenticated `GET http://127.0.0.1:9879/events`:

```json
{"id":"4a3265f1-bfab-4d15-9c84-ed9f91e829ac","timestamp":"2026-01-01T00:00:00Z","direction":"ear","text":"カレナ、こんにちは"}
```

`id` is a new UUID and `timestamp` is the UTC recognition time. The event stream emits one UTF-8 JSON object per line, has no replay guarantee, and permits one active subscriber; a second subscriber receives `409`. The API uses bearer-token authentication with `EAR_SPIKE_API_TOKEN` and `Cache-Control: no-store`. The console accepts only non-empty `ear` events within 60 seconds of its clock and suppresses duplicate IDs. Speech segments are held in memory only and capped at 60 seconds; VAD closes them on silence or at that maximum. In bridge mode, stdout is reserved for the bridge's UTF-8 NDJSON transport; logs remain on stderr. Whisper uses the Japanese initial prompt `カレナ、カレナさん、カレナちゃん、けろ、けろくん、けろちゃん`. Text containing `カレナ` starts conversation mode; during the configured timeout (default 30 seconds; `CONVERSATION_TIMEOUT_SECONDS`, 1–86400), subsequent utterances do not need the wake word. Successful spoken responses reset the timeout. The console logs conversation start, remaining time and expiration. `Ctrl+Shift+F9` globally toggles microphone mute; if the hotkey is unavailable, press `M` while the console is focused.

Errors: `401` missing/invalid token; `409` another event-stream client is already connected.

## Mouth API

Run `dotnet run --project MouthSpike -c Release -- --serve`. The service binds to `127.0.0.1:9878`; configure `MOUTH_SPIKE_API_TOKEN` and `IRODORI_TTS_TOKEN` in the environment. The underlying Irodori endpoint must also be loopback. MouthSpike defaults to the native `POST /v1/irodori/synthesize` API; set `IRODORI_TTS_API_MODE=openai-compatible` only for servers that require `/v1/audio/speech`, and configure `IRODORI_TTS_MODEL` for that mode. Startup logs show `apiMode`, default `seedMode`, seed, and captions; each synthesis logs the actual resolved mode and values. All JSON log text uses the default System.Text.Json encoder, escaping non-ASCII characters.

Fixed-seed requests use the local reference file described in the README, by default `%LOCALAPPDATA%\karena-desktop\reference.wav`, or the absolute local path in `IRODORI_TTS_REFERENCE_AUDIO`. Irodori must see the same file. The native request sends `reference_audio` and omits `voice_caption` because Irodori rejects their combination; `style_caption` remains active. A missing file fails synthesis with 503. Set `IRODORI_TTS_REFERENCE_AUDIO=none` to explicitly disable reference audio (also required for openai-compatible mode). Random-seed requests never use the reference. The per-synthesis `referenceAudio` log is a boolean, not the file path.

### `GET /status`

Returns `200 application/json` with `Cache-Control: no-store`:

```json
{"isSpeaking":true,"expiresAt":"2026-01-01T00:00:01Z","historySince":"2025-12-31T23:59:00Z","intervals":[{"start":"2026-01-01T00:00:00Z","end":"2026-01-01T00:00:01Z"}]}
```

`intervals` records recent guard intervals (at most two minutes and 4096 intervals); `historySince` is the earliest time for which this response has complete history. The guard remains active throughout actual playback and for `MOUTH_GUARD_TAIL_MS` after playback (default 1500 ms). During playback, the expiry is renewed and the console polls status. The expiry remains finite if the mouth process stops. The ear rejects any segment overlapping an interval, or beginning before `historySince`. When status is unavailable, the ear normally drops segments. After a confirmed connection refusal and a previously valid status, it resumes only for segments beginning after both the last observed expiry and 60 seconds after the first refusal. Without a prior valid status it waits for the service to become available.

### `POST /speak`

Authenticated JSON request, maximum 16 KiB:

```json
{"id":"4a3265f1-bfab-4d15-9c84-ed9f91e829ac","timestamp":"2026-01-01T00:00:00Z","text":"こんにちは"}
```

The body must contain a non-empty UUID, text of at most 4096 characters, and a timestamp within 60 seconds of server time. Optional `voiceCaption` and `styleCaption` must be nonempty and at most 4096 characters each. Optional `seed` is an unsigned 64-bit integer; `randomSeed: true` requests a newly generated seed and cannot be combined with `seed`. If no seed override is supplied, the fixed default seed is `371262051296519782`, with the captions listed in the README. Per-request values override `IRODORI_TTS_VOICE_CAPTION`, `IRODORI_TTS_STYLE_CAPTION`, and `IRODORI_TTS_SEED`; the environment overrides the defaults. Set `IRODORI_TTS_SEED=random` or send `randomSeed: true` for optional voice discovery. MouthSpike logs the actual `apiMode`, `seedMode` (`fixed` or `random`), captions, and seed passed to Irodori for every synthesis; do not include secrets in captions. The same ID is accepted at most once during that freshness window. The response waits for queued synthesis and playback to complete:

```json
{"id":"4a3265f1-bfab-4d15-9c84-ed9f91e829ac","synthesisMs":420.5,"playbackMs":860.1,"seed":371262051296519782,"voiceCaption":"","styleCaption":"明るく元気に、親しみを込めて話す。好きな人と話すときは少し甘く、照れたような柔らかさが混じる。"}
```

The response contains the **resolved values actually used for synthesis** (including configured defaults and generated random seeds). `voiceCaption` is empty when reference audio replaces it. The console displays these values as Unicode-escaped JSON in its `[mouth]` log line so captions remain legible even when a console decodes output using a legacy code page.

Errors: `400` malformed, empty, or stale request; `401` authentication failure; `409` duplicate ID; `413` oversized request; `503` synthesis or playback failure. Status and speech responses are not cached. The service logs synthesis/playback transitions and the expiring speech guard, never tokens.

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
