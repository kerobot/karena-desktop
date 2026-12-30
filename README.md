# Karena Desktop

## 現在の構成

このリポジトリは `IntegrationConsole` を中心にした**ローカル・ブラウザー優先**の会話アプリです。ブラウザーUIは `http://127.0.0.1:9879/` で配信し、統合コンソールがマイク取得、VAD・音声認識、ローカル llama-server、文単位の音声合成、任意のカメラ取得を連携します。サービスはループバック限定・認証付きで運用し、音声はメモリ上で処理して保存しません。

| 構成 | 推奨設定・動作 |
|---|---|
| 音声合成 | 公式 Irodori TTS を `127.0.0.1` で起動し、MouthSpike は `127.0.0.1:8088` の `irodori-tts` / `karena` を使用 |
| ローカル LLM | Vulkan 対応 `llama-server` と IQ3_M GGUF。起動時に `--n-cpu-moe 24` を指定 |
| 発話 | 生成・音声再生とも文単位ストリーミングが既定で有効 |
| メモリ | 入室時に「記憶をリセットして始める」を選ぶと、関係性 state・要約・プロセス内履歴をリセット（設定ファイルは保持） |

- `IntegrationConsole`: 統合実行部と認証付き Web API/UI。ローカルマイクを使い、他の部品を連携します。
- `MouthSpike`、`EarSpike`、`EyeSpike` / `EyeSpike.Core`: Phase 0 スパイクから始まり、現在も統合経路で使用します。名前だけを理由に不要と判断しないでください。
- `ChatApp`: 比較用に残す独立した WPF 会話クライアント。主画面ではありません。
- `Bridge`: 任意の UTF-8 NDJSON transport。SSH 認証とホスト鍵検証はアプリ外で設定します。

主な操作画面はブラウザーです。WPF は比較用の別クライアントであり、イベントストリームは同時に1クライアントだけ接続できます。

## 統合アプリの起動

Windows 11、.NET 10 SDK、音声/LLM ランタイムに対応する Vulkan ドライバー、ローカルに用意したモデルファイルを使用します。モデル、トークン、生成画像、実行時メモリはリポジトリに入れないでください。

1. シークレット管理等を使って、プロセス環境に `EAR_SPIKE_API_TOKEN`、`MOUTH_SPIKE_API_TOKEN`、`IRODORI_TTS_TOKEN`、`LLAMA_API_KEY`、`SILERO_VAD_MODEL`、`WHISPER_MODEL` を設定します。カメラを使う場合だけ `EYE_SPIKE_TOKEN` も設定します。トークンの値をコマンド履歴やログに残さないでください。
2. 公式 Irodori TTS サーバーを `127.0.0.1` のみに bind して起動し、bearer-token 認証を有効にします。続けて[公式 TTS の環境変数](#公式-irodori-tts-推奨構成)を設定し、MouthSpike を起動します。サーバー自体の起動手順は信頼できる配布元の同梱ドキュメントに従ってください。

   ```powershell
   dotnet run --project MouthSpike -c Release -- --serve
   ```

3. ローカル環境に合う IQ3_M 形式の GGUF を使って `llama-server` を起動します。推奨コマンドは[ローカル LLM](#ローカル-llm)を参照してください。
4. 統合実行部を起動します。

   ```powershell
   dotnet run --project IntegrationConsole -c Release
   ```

   認証付き Web UI/API とマイク処理が起動し、IntegrationConsole 動作中はマイク入力を継続取得します。使用中表示で状態を確認できます。ブラウザーで `http://127.0.0.1:9879/` を開き、入室画面で `EAR_SPIKE_API_TOKEN` を入力します。マイクのミュート切り替えは `Ctrl+Shift+F9`。グローバルホットキーが使えない場合はコンソールにフォーカスして `M` を押します。音声は保存しません。終了は Ctrl+C です。
5. カメラを一度取得する場合は `EyeSpike` の画面でカメラを ON にし、`dotnet run --project IntegrationConsole -c Release -- --capture-eye` を実行します。このコマンドは画像をメモリ内に保持し、表示・記録・保存しません。

### 公式 Irodori TTS（推奨構成）

推奨する公式サーバー接続のため、MouthSpike 起動前に次の環境変数を設定します。

```powershell
$env:IRODORI_TTS_API_MODE = "official"
$env:IRODORI_TTS_URL = "http://127.0.0.1:8088/"
$env:IRODORI_TTS_MODEL = "irodori-tts"
$env:IRODORI_TTS_VOICE = "karena"
```

公式サーバーは `127.0.0.1` のみに bind し、bearer-token 認証を受け付け、設定した voice 名に対応する音声アセットを用意してください。クライアントの voice 名既定値は `karena` ですが、サーバー側のファイル配置はこのリポジトリから確認できないため、利用するサーバーの配布元ドキュメントで確認してください。これは推奨構成で、プログラムの暗黙の API mode 既定値ではありません。`IRODORI_TTS_API_MODE` が未設定なら、現在のコードは互換用 Rust/native API（`http://127.0.0.1:9880/`）を選びます。公式 mode は明示指定が必要です。

このリポジトリに含まれるのはクライアント実装だけで、公式 TTS サーバーのソースや実行ファイル・起動オプションはありません。そのためサーバー自体の起動コマンドはここでは検証できません。信頼できる配布元からサーバーを別途入手し、版に合った手順で `127.0.0.1:8088` と bearer-token 認証を設定してください。MouthSpike クライアントは `Authorization: Bearer` ヘッダーで認証し、`POST /v1/audio/speech` を呼び出します。token の実値は秘密管理からプロセス環境へ渡し、コマンドや履歴に直接書かないでください。次のコマンドで MouthSpike のローカル API を起動します。

```powershell
dotnet run --project MouthSpike -c Release -- --serve
```

現在の音声設定のソース既定値は一般的な voice/style caption と固定 seed `42` です。統合コンソールでは `INTEGRATION_VOICE_CAPTION`、`INTEGRATION_VOICE_SEED`、`INTEGRATION_STYLE_CAPTION` でローカル上書きできます。memory が有効な場合は選択された `humidity.json` レベルの style-caption が `INTEGRATION_STYLE_CAPTION` より優先されます。memory 無効時は同変数が fallback です。Whisper の追加語彙 `INTEGRATION_WHISPER_PROMPT` は組み込み wake-word prompt の後に連結されます。設定値は各自の環境に置き、共有ドキュメントに含めないでください。

### ローカル LLM

配布元、ライセンス、ハッシュを確認した IQ3_M GGUF モデルをローカルに用意してください。モデルはこのリポジトリから取得せず、コミットもしません。Vulkan 対応 llama-server の推奨起動コマンド:

```powershell
llama-server -m <path-to-IQ3_M-GGUF> -dev Vulkan0 -ngl 99 --n-cpu-moe 24 -c 8192 --parallel 1 -ctk q8_0 -ctv q8_0 -fa on --host 127.0.0.1 --port 8080 --api-key $env:LLAMA_API_KEY --no-context-shift
```

`IntegrationConsole` は `LLAMA_API_KEY` を `Authorization: Bearer` で送信しますが、llama-server は環境変数だけでは認証設定されません。値を秘密管理から環境へ渡したうえで、サーバー起動引数 `--api-key` に同じ値を設定してください。例の `$env:LLAMA_API_KEY` は設定済み環境変数を参照し、実際の token をコマンド履歴へ直接入力しません。`--api-key` は起動引数へ展開されるため、プロセス引数を参照できる利用者には露出し得ます。OS のプロセスアクセス制御を適用し、コマンドラインを無関係な利用者と共有しないでください。統合クライアントの接続先は `http://127.0.0.1:8080` 固定です。`/v1/chat/completions/input_tokens` 対応ビルドを使い、サーバー側 prompt logging は無効にしてください。

### ブラウザー UI とメモリ操作

ブラウザー UI は `IntegrationConsole` が `http://127.0.0.1:9879/` で配信し、`EAR_SPIKE_API_TOKEN` で認証します。チャット、状態、イベント、許可リスト内画像の取得に認証付きローカル API を使い、外部 origin は受け付けません。比較用の WPF `ChatApp` と同時に使わないでください。イベントストリームは購読者1つに制限されます。

実行時メモリと persona 設定は既定でリポジトリ外の `%LOCALAPPDATA%\karena-desktop\memory` にあります。ブラウザーの入室画面で「記憶をリセットして始める」を選んで確認すると、関係性 state と要約を同じディレクトリ内へバックアップ後、state・要約・プロセス内会話履歴をリセットします。persona/configuration ファイルは保持します。確認をキャンセルすると入室しません。`INTEGRATION_MEMORY_DIR` で保存先を変更できます。メモリやバックアップには個人の会話情報が含まれるため、コミットしないでください。

応答生成と音声再生の文単位ストリーミングは既定で有効です。脳は確定した文から送り、MouthSpike は一発話として受けて後続文の合成中に再生を開始します。`INTEGRATION_BRAIN_STREAMING=0` は生成ストリーミングを、`MOUTH_SPIKE_SENTENCE_STREAMING=0` は文分割再生を無効にします。詳細は [`docs/phase-1-apis.md`](docs/phase-1-apis.md) を参照してください。

## 過去の Phase 0/1 検証記録

以下は以前のスパイク・検証記録を残したものです。前半の推奨起動手順と混同しないでください。現在の部品/API の動作は [`docs/phase-1-apis.md`](docs/phase-1-apis.md) を参照し、古い例を使う場合は現在の環境既定値と照合してください。

コンソールと NDJSON protocol の出力には UTF-8 を使用します。Bridge mode では stdout を protocol 用にし、診断ログは stderr に出します。

### WPF 比較クライアント（過去の Phase 4）

`ChatApp` は UI 比較のため残している独立した Windows WPF 会話クライアントです。ブラウザーと同じ認証 API に接続し、現在のブラウザー優先 UI を置き換えるものではありません。`IntegrationConsole` を起動し、WPF プロセス環境に `EAR_SPIKE_API_TOKEN` を設定して `dotnet run --project ChatApp -c Release` を実行します。イベントストリームは購読者1つのため、ブラウザーとどちらか一方を使います。

部屋背景・キャラクター画像・表情差分は `%LOCALAPPDATA%\karena-desktop\images` に置くと読み込まれます。ファイル名は `room.png`、`karena.png`、`happy.png`、`blushing.png`、`wateryeyes.png`、任意の `blink.png` です。背景やキャラクター画像が無い場合はプレースホルダーを使い、表情差分が無い場合は `karena.png` にフォールバックします。画像ファイルはリポジトリに追加しないでください。

ブラウザーは既定で `EAR_SPIKE_API_TOKEN` と `http://127.0.0.1:9879/` を使います。`KARENA_CHAT_API_URL` で別の loopback HTTP URL を指定できます。UI は会話状態を表示し、地の文・ユーザー入力・キャラクターの発話を区別します。

ブラウザー UI が主な会話クライアントで、同じ認証 API を使います。`IntegrationConsole` 起動後に `http://127.0.0.1:9879/` を開き、入室画面で `EAR_SPIKE_API_TOKEN` を入力します。token はタブのメモリ内だけに保持します。マイク取得と音声出力は `IntegrationConsole` と `MouthSpike` が担当します。

部屋・キャラクター画像は `%LOCALAPPDATA%\karena-desktop\images` に配置できます（`room.png`、`karena.png`、`happy.png`、`blushing.png`、`wateryeyes.png`、任意の `blink.png`）。画像は認証付き許可リスト経由でのみ配信し、ファイルがない場合は placeholder を使います。静的ファイルと API は loopback 限定で、外部 origin は受け付けません。

ログには VAD、認識、wake-word、Bridge transport、合成、再生の所要時間が含まれます。API エラーと NDJSON の詳細は [`docs/phase-1-apis.md`](docs/phase-1-apis.md) を参照してください。Bridge mode は標準入出力を transport に使い、診断ログを stderr に分けます。

### Phase 1 LLM リクエスト動作（過去の実装記録）

ローカル LLM はメモリ内の会話履歴を使い、リクエスト前に llama-server へ入力 token 数を問い合わせます。設定した context budget に収めるため必要に応じて古いターンを削除します。エラー時に応答本文や token をログに出しません。サーバー側 prompt logging は無効にしてください。現在推奨するモデルと起動コマンドは前掲の「ローカル LLM」を参照してください。

過去の Phase 1 実装値として、会話生成は temperature `0.7`、top-p `0.9`、repeat-penalty `1.05`、最大256 tokenを使用します。context 上限は8192 tokenで、出力枠と32 tokenの余裕を確保し、超える場合は古いユーザー／応答ペアから削除します。現在もコードの既定値として使われているため、変更時は docs とテストを更新してください。

### ローカルメモリ

メモリ機能は既定で有効です。`personality.txt`、`state.json`、`summaries.jsonl`、`humidity.json` はリポジトリ外の `%LOCALAPPDATA%\karena-desktop\memory` に保存されます。欠けたファイルはアプリ既定値で初期化します。ローカル設定・実行時データをリポジトリに追加しないでください。

入室画面で「記憶をリセットして始める」を選んで確認すると、`state.json` と存在する `summaries.jsonl` を `backups/<timestamp-id>/` にバックアップしてから、関係性 state・要約・プロセス内会話履歴をリセットします。`personality.txt` と `humidity.json` は保持します。確認をキャンセルすると入室しません。`INTEGRATION_MEMORY_DIR` で保存先を変更できます。

通常終了時には LLM が会話要約を追記する場合があり、次回起動時に直近の要約を読み込みます。`INTEGRATION_MEMORY_SUMMARY_COUNT` は0～20件（既定3件）を選択します。短期履歴圧縮は既定で3000 tokenを閾値とし、直近6往復を残します。`INTEGRATION_HISTORY_COMPRESSION_TOKENS`、`INTEGRATION_HISTORY_RECENT_TURNS`、`INTEGRATION_HISTORY_COMPRESSION=0` で調整できます。メモリファイルには個人の会話情報が含まれる場合があります。

memory 有効時は `humidity.json` の現在レベルが style-caption を指定し、`INTEGRATION_STYLE_CAPTION` より優先されます。`INTEGRATION_MEMORY=0` または `false` で memory を無効にした場合、同環境変数は style の fallback です。`INTEGRATION_VOICE_CAPTION` と `INTEGRATION_VOICE_SEED` は統合コンソールの音声設定を上書きします。`INTEGRATION_WHISPER_PROMPT` は組み込み wake-word prompt に追加語彙を連結します。個人設定はローカルファイルか環境変数に置き、共有ドキュメントに含めないでください。

「見て」「見てください」などの明示的な依頼時のみ EyeSpike から一枚取得して LLM に送ります。カメラ ON、`EYE_SPIKE_TOKEN`、画像入力に対応したモデルと対応する multimodal projector（llama-server の `--mmproj`）が必要です。対応物の出どころ・ライセンス・ハッシュと追加 VRAM を使用前に確認してください。OFF、未設定、非対応や画像を含めたコンテキスト超過時は応答に失敗し、画像をファイルや履歴に保存しません。自然言語の完全な意図判定ではなく、上記の言い回しを認識する簡易判定です。

### 音声設定とストリーミング（過去の Phase 1 記録）

統合コンソールは既定で固定 voice mode です。`--voice-mode random` または `INTEGRATION_VOICE_MODE=random` は発話ごとに異なる seed を選びます。現在の固定 seed のソース既定値は `42` です。必要に応じて `INTEGRATION_VOICE_CAPTION`、符号なし64-bit整数の `INTEGRATION_VOICE_SEED`、`INTEGRATION_STYLE_CAPTION` をローカル設定してください。memory 有効時は `humidity.json` の現在レベルが `INTEGRATION_STYLE_CAPTION` を上書きし、memory 無効時は同変数が fallback です。発話ごとの設定は最初の文を送る時に決定されます。

`IRODORI_TTS_API_MODE=official` は公式 OpenAI-compatible `POST /v1/audio/speech` route を選びます。現在の推奨 endpoint/model/voice は前掲の設定を参照してください。変数未指定時は Rust/native route `http://127.0.0.1:9880/` に fallback します。公式リクエストには `model`、`input`、`voice`、`response_format`、`irodori.style_caption` / `irodori.seed` を含みます。認証 token は `IRODORI_TTS_TOKEN` から取得します。

クライアントは `Authorization: Bearer` header を使い、解決済み voice/style 設定と seed をログに出します（token は出しません）。caption の値はログに出るため、個人情報や秘密を含めないでください。

脳の生成 streaming と MouthSpike の文単位再生は既定で有効です。統合側は1つの `POST /speak` の初期 JSON object に最初の確定文を入れ、以後は NDJSON 1行ごとに JSON string を送ります。request body 終了で発話完了です。MouthSpike は受信済みの文を再生しながら次の文を合成します。`INTEGRATION_BRAIN_STREAMING=0` で生成 streaming を、`MOUTH_SPIKE_SENTENCE_STREAMING=0` で文単位再生を無効化できます。`MOUTH_SPIKE_TAG_CARRYOVER=0` は最初の文からの tag 引き継ぎを止めます。wire format と失敗時の挙動は API ガイドを参照してください。

MouthSpike は1つ先の文を先行合成し、再生開始前から最初のチャンクの再生時間と guard tail を使って発話ガードを開始します。チャンク間はガード期限を延長します。標準の文分割は句読点・改行で区切り、短い文を結合して約20文字以上にします。文頭の発話 tag は後続チャンクへ引き継ぎ可能ですが、息・ため息等の区切り tag は重複させません。途中の合成に失敗した場合、現在の再生終了後に残りを打ち切り、口 API はエラーを返します。ログにはチャンクの文字数・合成時間・最初の再生開始までの時間を出します。

#### 過去の native 参照音声・固定/random 比較手順

この過去の検証手順は Rust/native 経路向けです。公式 route は voice をサーバー側で選ぶため、ローカル reference WAV を使いません。テスト用の文章・caption・seed はローカル環境変数から渡し、公開ドキュメントに個人設定を書かないでください。

1. トークン認証付きの native Irodori API を `127.0.0.1` だけに bind して起動します。秘密管理から `IRODORI_TTS_TOKEN`、`IRODORI_TTS_VOICE_CAPTION`、`IRODORI_TTS_STYLE_CAPTION`、`IRODORI_TTS_SEED` をプロセス環境へ設定します。テスト文章は個人情報を含まないものにします。
2. `POST http://127.0.0.1:9880/v1/irodori/synthesize` に WAV 出力を要求し、生成結果を `%LOCALAPPDATA%\karena-desktop\reference.wav` へ保存します。ファイルはリポジトリ外に置きます。MouthSpike と Irodori の両方から読める絶対パスが必要です。`IRODORI_TTS_REFERENCE_AUDIO` で別のローカルパスを指定できます。
3. Rust/native 固定 mode で実行すると MouthSpike は `reference_audio` を native request に送り、サーバーが参照音声を使います。この場合 `voice_caption` は送らず、style-caption は有効です。参照ファイルが見つからない場合は合成を失敗させます。`IRODORI_TTS_REFERENCE_AUDIO=none` で参照を無効化できます。
4. 同じ入力で固定 mode と `INTEGRATION_VOICE_MODE=random` を比較します。固定時は参照音声が有効、random 時は参照音声なしで新しい seed が使われることを `synthesis voice` ログで確認し、出力を試聴します。必要なら同じ native request を同じ server/GPU で2回送り、WAV の SHA-256 を比べます。一致しない場合も seed/caption の無視を意味しません。GPU や driver による非決定性を考慮し、同じ条件で再試行します。
5. CLI と Mouth API の同じ固定設定で、`dotnet test MouthSpike.Tests -c Release` の `Speak_DefaultSettingsUseSameNativePayloadAsDirectClient` が送信先・payload の一致を確認することもできます。検証後は音声を必要に応じて削除し、リポジトリへ追加しないでください。

### 自己ループ対策の調整

各オプションは起動前に該当プロセスの環境変数で設定します。未設定なら既定値を使用します。

| 環境変数 | 設定先 | 既定値 | 範囲・内容 |
| --- | --- | --- | --- |
| `MOUTH_GUARD_TAIL_MS` | MouthSpike | `1500` | 0～60000 ミリ秒。実際の再生終了後もガードを維持する時間。 |
| `MOUTH_SPIKE_SENTENCE_STREAMING` | MouthSpike | `1` | `1`: 文単位で先読み再生、`0`: 全文合成。 |
| `MOUTH_SPIKE_TAG_CARRYOVER` | MouthSpike | `1` | `0`: 文頭タグの後続チャンクへの引き継ぎを無効化。 |
| `INTEGRATION_BRAIN_STREAMING` | IntegrationConsole | `1` | `0` または `false` で脳のトークンストリーミングを無効化し、全文生成後に口へ渡す。 |
| `INTEGRATION_HISTORY_COMPRESSION` | IntegrationConsole | `1` | `0` または `false` で短期会話履歴の非同期要約圧縮を無効化。 |
| `INTEGRATION_HISTORY_COMPRESSION_TOKENS` | IntegrationConsole | `3000` | 1～8192。システムプロンプトを含む履歴トークン数がこの値を超えると古い会話を圧縮。 |
| `INTEGRATION_HISTORY_RECENT_TURNS` | IntegrationConsole | `6` | 1～100。圧縮時に直近に残す会話の往復数。 |
| `EAR_VAD_THRESHOLD` | IntegrationConsole | `0.65` | 0～1。Silero の発話確率がこの値以上のフレームを発話として扱う。小数点は `.`。 |
| `EAR_MIN_SPEECH_MS` | IntegrationConsole | `450` | 0～60000 ミリ秒。通常区間のVAD有声フレーム合計の最小値（パディングと無音を除く）。誤検出の抑制は主にno-speech判定と再生ガードが担います。 |
| `EAR_MIN_WAKE_ONLY_SPEECH_MS` | IntegrationConsole | `900` | 0～60000 ミリ秒。「カレナ」だけの認識に要求する有声時間。短い残響・誤認識で起動しにくくする。 |
| `EAR_NO_SPEECH_THRESHOLD` | IntegrationConsole | `0.35` | 0～1。Whisper の no-speech 確率がこの値以上なら区間を破棄。小数点は `.`。 |

発話区間が再生中または再生後の猶予と少しでも重なれば認識前に破棄し、理由・区間長・speech/no-speech確率（未取得の場合は `n/a`）をログに出します。短いウェイクワード単独認識にも専用の最短有声時間を適用します。口の状態を取得できない場合は破棄します。ただし以前に正常な状態を取得していて接続拒否が続く場合は、最後に確認したガード期限と接続拒否から60秒の両方が過ぎてから始まった区間を受け付け、口が停止しても耳が永久に止まらないようにします。接続復帰後は口の履歴を再確認します。認識・応答処理中に溜まった音声や、古くなった音声は破棄し、遅れて認識しません。誤検出が続く場合はVAD閾値や最短長を上げるか、no-speech閾値を下げてください。実際の音量・反響・発話の取りこぼしを確認しながら調整します。

### テスト（実機不要）

```powershell
dotnet test IntegrationConsole.Tests -c Release
dotnet test MouthSpike.Tests -c Release
dotnet test EyeSpike.Tests -c Release
dotnet test Bridge.Tests/Bridge.Tests.csproj -c Release
```

### Windows 11 実機検証

1. EyeSpike、MouthSpike、Irodori-TTS、llama-server を起動し、各サービスが `127.0.0.1` のみで待ち受けることを `Get-NetTCPConnection -State Listen` で確認します。
2. EyeSpike の画面でカメラを ON にし、環境変数とモデルパスを設定して統合コンソールを起動します。マイク使用中表示と `Ctrl+Shift+F9` によるミュート／解除を確認します。
3. 「カレナ、こんにちは」と話し、VAD 区切り、認識テキスト・時間、ウェイクワード判定、応答、合成・再生、発話終了から再生開始までのレイテンシが時系列で表示されることを確認します。再生中に話し、発話中ガードによる認識破棄ログも確認します。発話 ID は認識・応答・再生ログ間で対応します。
4. 別コンソールで `dotnet run --project IntegrationConsole -c Release -- --capture-eye` を実行し、解像度と取得時間・往復時間が表示され、画像が保存・表示・ログ出力されないことを確認します。OFF 状態では EyeSpike が `409` を返すことを確認します。
5. MouthSpike を一度停止しても耳のマイク入力・認識が継続し、再起動後に応答が再開することを確認します。最後にログと出力を点検し、トークン、画像、音声サンプルが含まれないことを確認します。
6. 「カレナ」と話して短い人格に沿った返事を聞き、30秒以内にウェイクワードなしで続けて話します。期限切れ後はウェイクワードが再び必要であること、数分の無音で応答しないこと、再生音を拾って自己応答しないことを確認します。対応する画像モデル使用時は「見て」と依頼した場合だけカメラ取得されることも確認します。耳・口・脳の同時稼働時の VRAM と応答速度を実機で確認し、画像生成時は脳を停止して VRAM を空けます。

16 kHz WAV を Silero VAD v5 で発話に分け、Whisper.net の Vulkan ランタイムで日本語認識するオフラインの検証用 CLI です。マイクやサービスは起動せず、音声を保存・送信しません。モデルと入力音声は各自で用意してください。

## 準備（Windows 11 x64）

1. .NET 10 SDK と対象 GPU / Windows に対応する Vulkan ドライバーを用意します。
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

`Loaded native runtime: Vulkan` は Vulkan **ライブラリのロード**を示すだけで、GPU 実行の証明ではありません。ログの `ggml_vulkan` の device 名が利用対象の GPU であること、GPU backend の初期化エラーや `no GPU found`、software Vulkan/CPU device の警告がないことを確認してください。CPU backend の初期化ログ自体は GPU 利用時にも現れます。Vulkan がロードできない場合はエラー終了しますが、ロード後に whisper.cpp が内部的に CPU にフォールバックする場合があるためログを確認してください。判定できない場合は GPU 実行とみなさないでください。

`VRAM` は Windows の GPU Process Memory パフォーマンスカウンターから、このプロセスの全 GPU の dedicated usage を250 ms間隔でサンプリングした最大値です。瞬間的なピークを見逃す可能性があり、GPU 全体の使用量や共有メモリではありません。カウンターが利用できない場合は `unavailable` と出力します。その場合はタスクマネージャー等で別途確認し、条件と値を記録してください。性能・認識精度・VRAM は使用する実機で確認してください。

## 過去の Phase 0: 口スパイク

`MouthSpike` は Irodori-TTS サーバーから WAV 応答を取得して NAudio で再生する CLI です。未指定時の Rust 経路は `/v1/irodori/synthesize`、`IRODORI_TTS_API_MODE=official` は公式 OpenAI 互換 `/v1/audio/speech` を使用します。テキストは FIFO キューで処理され、1つの発話が再生されるまで次の合成・再生を開始しません。発話中ガードの期限は音声の長さと猶予時間を加算し、開始・延長・終了をログに出します。合成クライアントと再生器はインターフェースで差し替えられるため、テストはサーバーや音声デバイスなしで実行できます。

既定では[Irodori-Rust `9370067`](https://github.com/HELPMEEADICE/Irodori-Rust/tree/9370067e990805fe9af3a9067979022bc5b71a3f) のネイティブ `POST /v1/irodori/synthesize` を使います。同サーバーの[`src/server.rs`](https://github.com/HELPMEEADICE/Irodori-Rust/blob/9370067e990805fe9af3a9067979022bc5b71a3f/src/server.rs) はネイティブルートの `text` をそのまま合成リクエストにし、[`src/engine.rs`](https://github.com/HELPMEEADICE/Irodori-Rust/blob/9370067e990805fe9af3a9067979022bc5b71a3f/src/engine.rs) は `seed` を初期ノイズとサンプリングへ、captionをVoice/Style条件へ渡します。公式 Irodori-TTS-Server を使う場合は `IRODORI_TTS_API_MODE=official` を指定します。ログには `apiMode`（`rust` / `official`）、実際の endpoint、voice、seedの `seedMode`（`fixed` / `random`）、captionの送信有無と値を表示します。

同じ入力・seed・captionをCLIと口APIで指定した場合、`dotnet test MouthSpike.Tests -c Release` の `Speak_DefaultSettingsUseSameNativePayloadAsDirectClient` が両入口の送信先と完全なリクエストpayloadが一致することを確認します。実際のサーバーで生成音声が安定するかは、同じ本番サーバー/GPUへ同一JSONを2回送信して、返却WAVをハッシュ比較します（PowerShell、トークンは環境変数から読み込み、WAVは一時フォルダーへ保存します）。これはCLIと口APIが共通で使用するネイティブ合成APIを直接検証します。

```powershell
$uri = "http://127.0.0.1:9880/v1/irodori/synthesize"
$testText = Read-Host "個人情報を含まないテスト文章"
$seed = [UInt64]$env:IRODORI_TTS_SEED
$body = @{
    text = $testText
    seed = $seed
    voice_caption = $env:IRODORI_TTS_VOICE_CAPTION
    style_caption = $env:IRODORI_TTS_STYLE_CAPTION
    response_format = "wav"
} | ConvertTo-Json -Compress
$headers = @{ Authorization = ("Bearer " + $env:IRODORI_TTS_TOKEN) }
$wav1 = Join-Path $env:TEMP "irodori-repeat-1.wav"
$wav2 = Join-Path $env:TEMP "irodori-repeat-2.wav"
Invoke-WebRequest -Method Post -Uri $uri -Headers $headers -ContentType "application/json" -Body $body -OutFile $wav1
Invoke-WebRequest -Method Post -Uri $uri -Headers $headers -ContentType "application/json" -Body $body -OutFile $wav2
Get-FileHash $wav1, $wav2 -Algorithm SHA256
```

一致するSHA-256はWAVバイト列が一致したことを示します。一致しない場合もseed/captionが無視されたとは限りません。Irodori-Rustはseedを使用しますが、GPUやドライバー等が異なると同一seedでもビット単位の一致を保証しないため、同一環境で再試行し、`synthesis voice` ログの `apiMode`、`seedMode`、seed、captionとサーバーのモデル・設定を併せて確認してください。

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
dotnet run --project MouthSpike -c Release -- "テスト用の短い文章。" "もう一つのテスト文章。"
```

4. ローカル環境変数で voice/style/seed を指定し、同じ seed で複数回合成して再現性を比較します。

```powershell
dotnet run --project MouthSpike -c Release -- --voice-caption $env:IRODORI_TTS_VOICE_CAPTION --style-caption $env:IRODORI_TTS_STYLE_CAPTION --seed $env:IRODORI_TTS_SEED "テスト用の短い文章。" "もう一つのテスト文章。"
```

`--voice-caption`、`--style-caption`、`--seed` はそれぞれ環境変数 `IRODORI_TTS_VOICE_CAPTION`、`IRODORI_TTS_STYLE_CAPTION`、`IRODORI_TTS_SEED` でも指定でき、CLI が優先されます。固定モードで参照音声を使う場合、voice caption は送信されません。seed は 0～18446744073709551615 の整数、または発話ごとに生成する `random` です。未指定の場合は決定済みの固定seedを使います。ランダム探索を行う場合は `--seed random` を付けてください。API の優先順位は上記「会話モードと声の調整」を参照してください。同じ seed でも文章やモデル、サーバー環境によって音声が完全に一致するとは限りません。発話テキストが `--` で始まる場合は、オプションの後に `--` を置いてください。

5. 2文とも順番どおり再生されること、ログに `speech guard entered`、`speech guard extended`、`speech guard exited` が出ることを確認します。音声終了後の猶予中は `IsSpeaking` が true となり、期限後は false になります。サーバー接続失敗時はアドレス、API パス、トークン、モデル名を確認してください。

## 過去の Phase 0: 目スパイク

`EyeSpike` は Windows 11 x64 用の WPF アプリです。**初期状態は OFF**。ON は取得許可だけであり、認証済みの `POST http://127.0.0.1:9877/capture` ごとに Windows の既定カメラを初期化し、JPEG を1枚取得してすぐ解放します。プレビュー・定期取得・外部送信・画像ログ・画像ファイル保存は行いません。画像は応答のためのメモリ上だけに存在し、履歴は保持しません（解放後のメモリの即時消去を保証するものではありません）。API の応答にも `Cache-Control: no-store` を付けます。クライアント側でも画像を保存・キャッシュしないでください。

### 取得方式の比較と出どころ

| 方式 | 特徴・スパイクでの判断 |
| --- | --- |
| [MediaCapture](https://learn.microsoft.com/uwp/api/windows.media.capture.mediacapture) | Windows 標準 API。JPEG のメモリ取得、OS のカメラ権限、非同期キャンセルが使えるため採用。初期化は WPF の UI/STA スレッドで実行。 |
| [OpenCvSharp](https://github.com/shimat/opencvsharp) | Apache-2.0。画像処理には便利だが、OpenCV 本体・Windows ネイティブランタイムの配布とライセンス確認が増えるため未導入。 |
| [DirectShow](https://learn.microsoft.com/windows/win32/directshow/directshow) | Windows 標準の旧 API。COM/filter graph の管理が必要で、新規実装では MediaCapture を優先。ラッパーは未導入。 |

外部カメラライブラリ・カスタムノードは追加していません。MediaCapture とホットキーの user32 は Microsoft の Windows OS API（Windows のライセンスに従う）です。.NET/WPF/ASP.NET Core は [Microsoft dotnet](https://github.com/dotnet) の公式実装（MIT、SDK 同梱の第三者通知も参照）。カメラ処理自体にネットワーク通信・ファイル書込みはなく、必要な権限は Windows のカメラアクセスのみです。NuGet は公式 nuget.org の既存テスト用パッケージ（xUnit: Apache-2.0、Microsoft.NET.Test.Sdk: MIT）だけを使用します。SDK の Windows ターゲット参照はビルド時に復元されます。

### API と操作

- トークンは環境変数 `EYE_SPIKE_TOKEN` に設定し、`Authorization` ヘッダーに `Bearer`、半角スペース、トークンの順で渡します。URL・ソース・ログには入れないでください。CORS は許可しません。
- バインド先は **127.0.0.1:9877 固定**で、`ASPNETCORE_URLS` 等でも外部公開しません。API から ON にする機能はありません。
- 画面のボタン、または **Ctrl + Shift + F8**（他アプリにフォーカス中も有効）で ON/OFF。ホットキーが他アプリと競合するなど登録できない場合は、起動を継続して画面に「ホットキー利用不可（画面ボタンのみ）」と表示します。状態ウィンドウは最前面で表示し、取得時は最小化から自動復元します。
- `● カメラ使用中`（赤）は初期化前から解放まで表示します。ON の要求待ち状態とは区別します。OFF 操作は進行中の取得をキャンセルし、解放完了を待ちます。ウィンドウを閉じる時も同じ処理を行います。OFF の間は取得層を呼びません。
- 応答: `200 image/jpeg`、認証失敗 `401`、OFF `409`、カメラなし・権限拒否・競合・取得タイムアウト（10秒）・キャンセル `503`。同時要求はキューに入れず拒否し、エラー本文にデバイス情報は出しません。
- `X-Image-Width` / `X-Image-Height`: 実際の解像度。`X-Capture-Ms`: 初期化・JPEG 取得・メモリ読取り・解放を含む時間。`X-Process-Cpu-Percent`: 同期間のプロセス CPU 時間を論理 CPU 数で正規化した概算（他の処理も含む）。GPU 使用率は自動測定せず、タスクマネージャーで記録します。

本スパイクでは定期取得と変化検知は実装せず、明示的な単発要求のみを検証します。低頻度取得が必要になった場合も、利用者が条件を許可した時だけ1fps以下に制限し、OFF を必ず優先してください。画素の変化だけで本人の在席を断定することはできません。

### カメラ・サーバー不要のテスト

取得層は `ICameraCapture` で抽象化し、`EyeSpike.Core` は Windows 非依存です。xUnit はフェイク取得層とインメモリ HTTP コンテキストを使い、ポートを開かずに認証、OFF、JPEG 応答・計測値、使用中状態、キャンセル・解放、同時要求と失敗処理を確認します。

```powershell
dotnet test EyeSpike.Tests -c Release
dotnet build EyeSpike -c Release
```

### Windows 11 実機検証

1. .NET 10 SDK、接続済みのカメラ、Windows の「設定 → プライバシーとセキュリティ → カメラ」でカメラアクセスとデスクトップアプリのアクセス許可を確認します。他のカメラアプリを閉じます。カメラの型番・ドライバー・Windows バージョンを記録してください。
2. リポジトリのルートで上記のビルド・テストを実行します。PowerShell 7 で、シークレット管理から十分に長いランダムなトークンを `EYE_SPIKE_TOKEN` に設定して `dotnet run --project EyeSpike -c Release` を起動します。未設定の場合は「EYE_SPIKE_TOKEN が未設定」、ポート `9877` が占有中の場合は「API ポート 9877 は使用中」と表示して起動を中止します。トークン値やカメラ情報などの例外詳細は表示しません。Ctrl + Shift + F8 が他アプリと競合する環境では、アプリが起動し、画面に「ホットキー利用不可（画面ボタンのみ）」と出ることを確認してください。その場合も画面ボタンから ON/OFF できます。別の PowerShell 7 にも同じトークンを設定します。
3. OFF のまま以下を実行し `409`、画像なし、カメラ LED/Windows 使用表示なしを確認します。トークンを省略・変更して `401` となることも確認します。

```powershell
$headers = @{ Authorization = [string]::Concat("Bearer ", $env:EYE_SPIKE_TOKEN) }
$r = Invoke-WebRequest -Method Post -Uri http://127.0.0.1:9877/capture `
    -Headers $headers -SkipHttpErrorCheck
$r.StatusCode
$r.Headers
```

4. ボタンで ON にしても LED が点灯せず、要求待ちの表示になることを確認します。上記要求を1回実行し、`200`、`image/jpeg`、非空の `$r.Content`、解像度・遅延・CPU ヘッダー、取得中の赤い画面表示とカメラ LED、終了後の解放を確認します。画像はこのクライアントのメモリ内だけで確認し、`-OutFile` は使いません。確認後 `$r = $null` とします。カメラによって初回画像の露出が安定せず暗くなることがあるため、画質も確認してください。継続プレビューでのウォームアップは行いません。
5. 別アプリにフォーカスを移して Ctrl + Shift + F8 で OFF にし、要求を繰り返してすべて `409` となり、カメラが一切起動しないことを確認します。取得中にも OFF、ウィンドウの閉じる操作を試し、取得が中断され LED が消えることを確認します。
6. カメラ切断、他アプリによる占有、カメラ権限拒否をそれぞれ試し `503` と使用中表示の解除を確認します。`Get-NetTCPConnection -LocalPort 9877 -State Listen` の `LocalAddress` が `127.0.0.1` だけであることを確認します。
7. タスクマネージャーの EyeSpike/dotnet プロセスの CPU・GPU・GPU エンジン表示を観測し、OFF、ON 待機、単発取得を同じ条件で比較します。GPU は CPU メモリでの取得でもドライバー処理に使われる可能性があります。短いピークは見逃すため、観測できなければ「測定不可」と記録し、0% と推定しないでください。遅延は複数回のヘッダー値から中央値・最大値を記録します。記録には型番、実解像度、遅延、CPU/GPU、権限状態だけを含め、画像やトークンは含めません。

実機の画質・デバイス互換性・LED の挙動・CPU/GPU 値は Windows 上で確認が必要です。このアプリは画像保存先を持ちません。将来保存を追加する場合は、利用者の明示的な許可、保存先、保持期間、削除手順を先に定義してください。
