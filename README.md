# Phase 0: 耳スパイク

16 kHz WAV を Silero VAD v5 で発話に分け、Whisper.net の Vulkan ランタイムで日本語認識するオフラインの検証用 CLI です。マイクやサービスは起動せず、音声を保存・送信しません。モデルと入力音声は各自で用意してください。

## 準備（Windows 11 x64）

1. .NET 10 SDK と、RX 9070 XT に対応する Vulkan ドライバーを用意します。
2. [Silero VAD 公式の v5 ONNX モデル](https://github.com/snakers4/silero-vad/blob/master/src/silero_vad/data/silero_vad.onnx) をダウンロードします。旧モデルや `silero_vad_16k_op15.onnx` ではなく `silero_vad.onnx` を使います。
3. [whisper.cpp の GGML モデル配布先](https://huggingface.co/ggerganov/whisper.cpp/tree/main)から `ggml-small.bin` と `ggml-large-v3-turbo-q5_0.bin` をダウンロードします。モデルのライセンスと配布元を確認してください。モデルは自動ダウンロードされません。
4. 「カレナ」を含む約10秒の音声を用意し、16 kHz、モノラル、16-bit PCM WAV に変換します。例えば FFmpeg がインストール済みなら `ffmpeg -i input.wav -ar 16000 -ac 1 -c:a pcm_s16le test.wav` です。音声とモデルはリポジトリ外に置いてください。
5. リポジトリのルートで `dotnet build EarSpike -c Release` を実行します。

## 実機検証

以下は **cmd.exe** での例です（パスは環境に合わせて変更）。`--log` はアプリがBOMなしUTF-8で直接書き込み、アプリ出力と Whisper のネイティブログの両方を保存します。ログには認識テキストと入力パスが含まれるため、公開前に内容を確認してください。

```cmd
dotnet run --project EarSpike C:\temp\test1.wav C:\temp\silero_vad.onnx C:\temp\ggml-small.bin --log C:\temp\small1.log
dotnet run --project EarSpike C:\temp\test1.wav C:\temp\silero_vad.onnx C:\temp\ggml-large-v3-turbo-q5_0.bin --log C:\temp\turbo1.log
```

同じ WAV と環境で両ログの認識テキスト（特に「カレナ」）、`Recognition`（VAD 後の全発話の推論時間）、`total`（モデル読み込みを含む経過時間）、`VRAM` を比較します。VAD 時間と発話範囲も記録されます。VAD は 512 サンプル単位で処理し、前64サンプルと LSTM state を引き継ぎます。既定では無音約512 ms で区切り、前後100 ms を付けます。会話に合わせて `--silence-ms 700 --padding-ms 150` のようにミリ秒で変更できます（各1～60000、無音時間は32 ms単位に切り上げ）。無音のみなら Whisper は起動しません。

標準出力を `>` でリダイレクトする方法は、シェルや後からログを開くエディタが文字コードを変換・誤判定する可能性があります。文字コードを固定したログが必要な場合は必ず `--log` を使ってください。コンソールにも同じ内容を表示します。

`Loaded native runtime: Vulkan` は Vulkan **ライブラリのロード**を示すだけで、GPU 実行の証明ではありません。ログの `ggml_vulkan` のデバイス名が RX 9070 XT であることと、GPU backend の初期化エラーや `no GPU found`、ソフトウェア Vulkan/CPU デバイスの警告がないことを確認してください。CPU backend の初期化ログ自体は GPU 利用時にも現れます。Vulkan がロードできない場合はエラー終了しますが、ロード後に whisper.cpp が内部的に CPU にフォールバックする場合はログの確認が必要です。判定できない場合は GPU 実行とみなさないでください。

`VRAM` は Windows の GPU Process Memory パフォーマンスカウンターから、このプロセスの全 GPU の dedicated usage を 250 ms 間隔でサンプリングした最大値です。瞬間的なピークを見逃す可能性があり、GPU 全体の使用量や共有メモリではありません。カウンターが利用できない場合は `unavailable` と出力します。その場合はタスクマネージャー等で別途確認し、条件と値を記録してください。RX 9070 XT での性能・認識精度・VRAM は実機で確認してください。

## Phase 0: 口スパイク

`MouthSpike` は外部の Irodori-TTS サーバーに OpenAI 互換の `/v1/audio/speech` リクエストを送り、WAV 応答を NAudio で再生する CLI です。テキストは FIFO キューで処理され、1つの発話が再生されるまで次の合成・再生を開始しません。発話中ガードの期限は音声の長さと猶予時間を加算し、開始・延長・終了をログに出します。合成クライアントと再生器はインターフェースで差し替えられるため、テストはサーバーや音声デバイスなしで実行できます。

確認した [Irodori-Rust の実装](https://github.com/HELPMEEADICE/Irodori-Rust/blob/9370067e990805fe9af3a9067979022bc5b71a3f/src/server.rs#L491-L568) では、OpenAI 互換 API も `voice_caption`、`style_caption`、`seed` を合成処理に渡すため、既存の API を維持しています。これらは Irodori-Rust の拡張であり、他の OpenAI 互換サーバーや異なるバージョンでは対応しているとは限りません。

### テスト

リポジトリのルートで実行します。

```powershell
dotnet test MouthSpike.Tests -c Release
```

### Windows 11 実機検証

1. Irodori-TTS サーバーを信頼できる配布元から用意し、HTTP API を `127.0.0.1:9880` のみに公開してトークン認証を設定します。サーバーのモデル名とボイス名、対応する OpenAI 互換 API 仕様を確認してください。モデルファイルはリポジトリ外に置きます。
2. .NET 10 SDK と、Windows の再生デバイスを利用できる状態にします。リポジトリのルートから `dotnet build MouthSpike -c Release` を実行します。
3. PowerShell でトークンとサーバー設定を環境変数に渡し、異なる短文を連続して再生します。トークンをソースやコマンド履歴に残さないよう、必要なら安全なシークレット管理から環境変数へ設定してください。

```powershell
$env:IRODORI_TTS_TOKEN = "<locally configured token>"
$env:IRODORI_TTS_MODEL = "<model name accepted by the server>"
$env:IRODORI_TTS_URL = "http://127.0.0.1:9880/"
$env:IRODORI_TTS_VOICE = "default"
dotnet run --project MouthSpike -c Release -- "こんにちは、カレナ。" "続けてもう一度話します。"
```

4. 声色と雰囲気を指定し、同じ seed で複数回合成して声の再現性を比較します。

```powershell
dotnet run --project MouthSpike -c Release -- --voice-caption "元気な女の子の声。高すぎず、少し高め。" --style-caption "明るく元気に、親しみを込めて話す。" --seed 42 "こんにちは、カレナ。" "続けてもう一度話します。"
```

`--voice-caption`、`--style-caption`、`--seed` はそれぞれ環境変数 `IRODORI_TTS_VOICE_CAPTION`、`IRODORI_TTS_STYLE_CAPTION`、`IRODORI_TTS_SEED` でも指定でき、CLI が優先されます。seed は 0～18446744073709551615 の整数です。未指定の項目はサーバーの既定値に従います。同じ seed でも文章やモデル、サーバー環境によって音声が完全に一致するとは限りません。発話テキストが `--` で始まる場合は、オプションの後に `--` を置いてください。

5. 2文とも順番どおり再生されること、ログに `speech guard entered`、`speech guard extended`、`speech guard exited` が出ることを確認します。音声終了後の猶予中は `IsSpeaking` が true となり、期限後は false になります。サーバー接続失敗時はアドレス、API パス、トークン、モデル名を確認してください。
