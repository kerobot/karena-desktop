# Phase 0: 耳スパイク

## Phase 1: 統合コンソール

`IntegrationConsole` は Windows の既定マイクを 16 kHz モノラルで常時取得し、Silero VAD の無音区切り、Whisper の日本語認識、ウェイクワード「カレナ」判定、ローカル LLM の応答、口 API 再生までを色分け・時刻付きログで表示します。音声はファイルに保存しません。認識イベントは Bridge 互換 NDJSON として標準出力へ出し、ログは標準エラーへ出します。既定は llama-server、`--bridge` では標準入出力上の `BridgeSession` を使います。橋の SSH 接続・ホスト鍵検証は呼び出し側で設定してください。

各コンソールアプリは入出力を BOM なし UTF-8 に設定します。合成時の caption などログ中の JSON は、文字化けを避けるため日本語を `\uXXXX` にエスケープして表示します（JSON として読み取れば元に戻せます）。認識テキストなど JSON 以外のログは対象外です。PowerShell 側でそれらが文字化けする場合は、起動前に `[Console]::OutputEncoding = [Text.Encoding]::UTF8` を実行してください。橋モードの NDJSON は UTF-8 バイト列で標準出力へ書き、診断ログは標準エラーへ分離します。

### 起動

1. .NET 10 SDK、Vulkan 対応ドライバー、Windows の既定マイクを用意し、`dotnet build IntegrationConsole/IntegrationConsole.csproj -c Release`、`dotnet build ChatApp/ChatApp.csproj -c Release` と `dotnet build MouthSpike/MouthSpike.csproj -c Release` を実行します。
2. MouthSpike、Irodori-TTS、llama-server、必要に応じて EyeSpike をそれぞれ起動します。MouthSpike の HTTP API は `dotnet run --project MouthSpike -c Release -- --serve` で起動し、`127.0.0.1:9878` のみで待ち受けます。EyeSpike は既定でカメラ OFF のため、キャプチャ前に画面で ON にします。llama-server の準備は次節を参照してください。
3. シークレット管理から `EAR_SPIKE_API_TOKEN`、`MOUTH_SPIKE_API_TOKEN`、`IRODORI_TTS_TOKEN`、`LLAMA_API_KEY`、目を使う場合は `EYE_SPIKE_TOKEN` を環境変数に設定します。`LLAMA_API_KEY` は llama-server と統合コンソールに同じ値を設定します（`--bridge` では不要）。モデルのパスは `SILERO_VAD_MODEL` と `WHISPER_MODEL` に設定してください。値をソース、コマンド履歴、ログに残さないでください。
4. `dotnet run --project IntegrationConsole -c Release` を実行します。マイク使用中は赤い表示が出ます。`Ctrl+Shift+F9` でグローバルミュートを切り替えます。ホットキー登録に失敗した場合は、コンソールにフォーカスして `M` を押します。Ctrl+C で終了します。
5. 目を単発取得する場合は、別コンソールで `dotnet run --project IntegrationConsole -c Release -- --capture-eye` を実行します。ログには解像度と遅延のみを出し、画像を表示・保存しません。

### Phase 4: 会話画面

`ChatApp` は会話ログとテキスト入力を表示する Windows WPF クライアントです。音声入力は引き続き `IntegrationConsole` が担当します。上記の手順で統合コンソールを起動したまま、別の PowerShell で `EAR_SPIKE_API_TOKEN` を同じ値に設定し、`dotnet run --project ChatApp -c Release` を実行してください。テキスト入力も音声入力と同じ脳・文単位の口ストリームを通ります。認証付きの会話 API は既存の `127.0.0.1:9879` だけで待ち受けます。

部屋背景・カレナ画像・表情差分は `%LOCALAPPDATA%\karena-desktop\images` に置くと読み込まれます。ファイル名は `room.png`、`karena.png`、`happy.png`、`blushing.png`、`wateryeyes.png` です。任意で `blink.png` を置くと瞬き差分にも使います。推奨サイズは背景が 1920×1080 などの 16:9、カレナ画像が透過 PNG の縦長 3:4〜4:5（座り姿全体を含むもの）、表情・瞬き差分がカレナ画像と同じキャンバス・比率で顔の位置と大きさを揃えたものです。背景やキャラクター画像が無い場合はグラデーション背景や描画プレースホルダーを使い、表情差分が無い場合は `karena.png` にフォールバックします。呼吸・瞬きは常時動作し、発話中は口の簡易アニメーションを動かします。画像ファイルはリポジトリに追加しないでください。

認証トークンは既定で `EAR_SPIKE_API_TOKEN`、API URL は `http://127.0.0.1:9879/` です。URL を `KARENA_CHAT_API_URL` で変更する場合も loopback HTTP 以外には接続しません。画面には親密度と湿度レベルを表すハートを表示し、ログの地の文／会話部／けろの発話を分けて表示します。

デザイン比較用のブラウザー版も同じ API で利用できます。統合コンソールを起動した状態で `http://127.0.0.1:9879/` をブラウザーで開き、`EAR_SPIKE_API_TOKEN` の値を入室画面に入力してください。トークンはページを開いている間だけメモリ上に保持し、認証付きのテキスト送信・会話イベント・状態・画像取得に使います。ブラウザー版も音声入力・発話は統合コンソールに任せます。WPF版と同時に使う場合はイベントストリームが一つしか接続できないため、会話表示クライアントはどちらか一方を使ってください。

部屋画像・カレナ画像・表情差分はWPF版と共通で `%LOCALAPPDATA%\karena-desktop\images` に置きます（`room.png`、`karena.png`、`happy.png`、`blushing.png`、`wateryeyes.png`、任意の `blink.png`）。画像は認証付きの許可リスト経由で配信し、未配置の場合は背景・キャラクターのプレースホルダーを表示します。静的ファイルとAPIは `127.0.0.1` でのみ配信されます。外部公開や別オリジンからの接続には対応しません。

区間ログには VAD 終了、認識時間、ウェイクワード、橋の往復時間と両端の発話 ID、TTS 合成・再生、発話終了から再生開始までの概算レイテンシが含まれます。サービス仕様、HTTP エラー、NDJSON の詳細は [`docs/phase-1-apis.md`](docs/phase-1-apis.md) を参照してください。橋モードでは標準出力・入力を SSH トランスポートに接続し、診断ログは標準エラーへ分離します。

### ローカル LLM

Gemma 4 26B-A4B uncensored の mradermacher imatrix i1-IQ2_M を選定しています。入手前に配布元・ライセンスを確認し、モデルをリポジトリ外に置いて `Get-FileHash -Algorithm SHA256 <モデルパス>` が `9bc83316fdf25aa05bfdd610da19257d9f87cade23f3f50d149bda5935f3bbd3` と一致することを確認してください。モデルは自動取得しません。

Vulkan 対応 llama-server の、`/v1/chat/completions/input_tokens` に対応したビルドを用意します。シークレット管理から `LLAMA_API_KEY` を設定した同一端末で次のように起動します（モデルパスは自分の環境に合わせる）。APIキーを引数に渡さず、環境変数で認証を有効にします。`--bridge` 以外の統合コンソールも同じキーを必要とし、接続先は `http://127.0.0.1:8080` 固定です。

```powershell
llama-server -m <モデルパス> -dev Vulkan0 -ngl 99 -c 8192 --parallel 1 -ctk q8_0 -ctv q8_0 -fa on --host 127.0.0.1 --port 8080 --no-context-shift
```

応答は人格プロンプトとメモリ内の会話履歴を使い、temperature 0.7、top-p 0.9、repeat-penalty 1.05、出力上限256トークンで生成します。毎回 llama-server に入力全体のトークン数を問い合わせ、出力枠と余裕32トークンを含め8192以内になるまで古い発話と返事のペアを削除します。現在の発話だけで超過する場合やサーバーエラー時は発話せず、耳の処理を続けます。会話履歴はプロセス終了時に要約して保存します。サーバー側のプロンプト保存・詳細ログは有効にしないでください。

短い返事を得るため推論モードの無効化を要求します。応答の `content` が空の場合は一度再試行し、それでも空や形式不正なら定型の再依頼を読み上げます。`reasoning_content` は読み上げず、失敗した会話は履歴に追加しません。形式エラー時は例外の安全な説明・自アプリのスタック・応答の型や `finish_reason` の種別のみをログに出し、受信した本文やトークンは出しません。モデルや llama-server のバージョンにより推論抑止が効かない場合は実機で設定を確認してください。

### 人格・長期記憶

既定で有効です。人格・関係性・要約・湿度設定は `%LOCALAPPDATA%\karena-desktop\memory` に作られる `personality.txt`、`state.json`、`summaries.jsonl`、`humidity.json` で管理します。ファイルは手動で編集・リセットできます。欠けた人格・状態・湿度設定は既定値で作成され、ログに記録されます。これらのファイルは外部サービスへ送らず、リポジトリには追加しないでください。

ブラウザーの入室画面で「記憶をリセットして始める」を選び、確認すると、入室前に関係性・長期要約・サーバー内の短期会話履歴が初期化されます。キャンセル時は入室しません。人格と湿度設定は保持されます。`state.json` と存在する `summaries.jsonl` は先に記憶ディレクトリ内の `backups/日時-固有ID/` に元のファイル名でコピーされ、退避先はログにも表示されます。退避ファイルにも個人の記憶が含まれるため、リポジトリに追加しないでください。`INTEGRATION_MEMORY_DIR` を指定した場合もそのディレクトリ内に退避します。

プロセス終了時に脳が会話を要約し、逐語録ではなく事実・約束・関係性の変化を `summaries.jsonl` に追記します。起動時は既定で直近3件を人格プロンプトへ追加します。`INTEGRATION_MEMORY_SUMMARY_COUNT` で0～20件に変更できます。要約生成に失敗しても会話は継続し、失敗をログに残します。関係性の状態更新は要約と同時に行い、親密度と恥ずかしさ・興味は一回につき最大1、経験段階は一段階までの変化に制限します。

長い会話では、既定で履歴が3000トークンを超えると古い部分を非同期で要約し、直近6往復をそのまま残します。この短期要約はセッション内だけで、記憶ファイルには保存しません。終了時の長期要約には圧縮後の履歴を使います。閾値・保持往復数の変更と無効化には、次の環境変数を使用します。

`--bridge` モードでも手動編集した状態に応じた style-caption を使いますが、会話要約は直接 LLM を使う通常モードの終了時のみ生成します。

`state.json` の親密度を下限として `humidity.json` の style-caption とタグ強度上限を選びます。新規設定の親密度しきい値は 0 / 2 / 4 / 8 です。既存の `humidity.json` は上書きしないため、以前の設定を使っている場合は手動でしきい値やタグ許可リストを編集してください。通常モードでは、明示的な親密表現、継続を示す短い発話に限った直前の会話、生成された既知タグの強度を使う簡易判定で、経験段階に応じた上限まで一時的に湿度を上げます。文脈より2段階以上強いタグは場面判定に使いません。自然言語の完全な意図判定ではなく、判定できなければ親密度の下限に戻ります。場面の判定は発話ごとにやり直し、選択レベル・理由・推定強度をログに出します。`INTEGRATION_HUMIDITY_SCENE=0`（または `false`）なら親密度のみで判定します。

応答タグは同ファイル内の `tagStrengths` の許可リストと上限で検証し、許可されないタグは読み上げ前に除去します。ストリーミング再生の style-caption は最初の文の送信時に確定するため、それ以降のタグによる変化は同じ再生の声には反映されません。固定モードの参照音声・voice-caption・seed `371262051296519782` は変わらず、style-caption のみ切り替わります。`INTEGRATION_MEMORY=0`（または `false`）で従来の人格・声・応答タグ処理に戻せます。保存場所は `INTEGRATION_MEMORY_DIR` で変更できます。

「見て」「見てください」などの明示的な依頼時のみ EyeSpike から一枚取得して LLM に送ります。カメラ ON、`EYE_SPIKE_TOKEN`、画像入力に対応したモデルと対応する multimodal projector（llama-server の `--mmproj`）が必要です。対応物の出どころ・ライセンス・ハッシュと追加 VRAM を使用前に確認してください。OFF、未設定、非対応や画像を含めたコンテキスト超過時は応答に失敗し、画像をファイルや履歴に保存しません。自然言語の完全な意図判定ではなく、上記の言い回しを認識する簡易判定です。

### 会話モードと声の調整

「カレナ」で会話モードが始まり、以後はウェイクワードなしでも応答します。口の再生が正常終了するたびに期限をリセットし、期限切れ後は再びウェイクワードが必要です。開始・終了と残り時間はログで確認できます。`CONVERSATION_TIMEOUT_SECONDS`（IntegrationConsole の環境変数、整数1～86400、既定30秒）で変更できます。再生ガードや無音フィルターは会話モード中も有効です。

既定は**固定モード**です。下記の手順で作った参照音声、seed `371262051296519782`、style-caption「明るく元気に、親しみを込めて話す。好きな人と話すときは少し甘く、照れたような柔らかさが混じる。」を使います。参照音声の生成時とランダム探索時は voice-caption「アニメっぽい元気で明るい女の子の声。少し高めだが高すぎない。」を使います。これは `MouthSpike --serve` を含む既定条件です。

CLIと口APIサーバーは同じ `IrodoriTtsClient` を使用し、統合コンソールは口APIを通じて同じ合成経路に到達します。各入口での優先順位は **CLI オプションまたは `/speak` リクエスト > MouthSpike 環境変数 > 固定既定値**です。環境変数は `IRODORI_TTS_VOICE_CAPTION`、`IRODORI_TTS_STYLE_CAPTION`、`IRODORI_TTS_SEED` を MouthSpike プロセスに設定します。seedを整数で指定すると固定され、`random` は発話ごとにランダムseedを生成します。API は `voiceCaption`、`styleCaption`、整数の `seed` または `randomSeed: true` を受け付けます。`randomSeed: true` と `seed` の同時指定はエラーです。

既定では文章を句読点・改行で分割し、短い文は約20文字以上になるまで結合します。最初のチャンクから再生し、次のチャンクを一つだけ先行合成します。全チャンクで同じ声の条件を使い、発話中のガードはチャンク間も維持します。途中の合成に失敗した場合は残りを再生せず、口APIはエラーを返します。ログにはチャンク数・文字数・合成時間と受付から最初の再生開始までの時間を表示します。従来の全文合成に戻すには `MOUTH_SPIKE_SENTENCE_STREAMING=0` を指定します。

文頭の話し方タグは後続チャンクにも引き継ぎ、短いチャンクでは追加するタグを抑えます。息やため息などの区切りタグは複製しません。合成に送る各チャンクのテキストと style-caption は口のログに出るため、秘密情報を含めないでください。`MOUTH_SPIKE_TAG_CARRYOVER=0` で引き継ぎを無効にできます。

`IRODORI_TTS_API_MODE` は全入口共通の経路設定です。未指定時は従来どおり Rust/native (`rust` または旧名 `native`) を使い、公式 Irodori-TTS-Server には `official`（旧名 `openai-compatible`）を指定します。Rust の既定接続先は `http://127.0.0.1:9880/`、公式の既定接続先は `http://127.0.0.1:8088/` です。公式経路の既定 model / voice は `irodori-tts` / `karena` で、サーバー側に `voices/karena.wav` を置きます。公式サーバーは `IRODORI_TTS_TOKEN` と同じキーで認証し、127.0.0.1 のみにバインドしてください。公式経路の設定例は次のとおりです（token はシークレット管理から設定します）。

```powershell
$env:IRODORI_TTS_API_MODE = "official"
$env:IRODORI_TTS_URL = "http://127.0.0.1:8088/"
$env:IRODORI_TTS_MODEL = "irodori-tts"
$env:IRODORI_TTS_VOICE = "karena"
```

公式経路は `POST /v1/audio/speech` に `model`、`input`、`voice`、`response_format` と、`irodori` 内の `style_caption` / `seed` を送信します。参照音声はサーバーの `voice` で選択するため、ローカル参照音声や voice-caption は送られません。固定モードでは既定の style-caption と seed `371262051296519782` を使い、ランダムモードでも従来どおり seed を発話ごとに変更します。Rust 経路は引き続き `POST /v1/irodori/synthesize` と従来の参照音声・caption の扱いを使います。起動時の `TTS configuration` と各合成の `synthesis voice` ログには経路、実際の endpoint、voice、caption の送信有無と送信値、seed を表示します（token は出力しません）。

統合コンソールは既定で `fixed` モードとなり、承認済みのvoice/style captionとseedをリクエストへ明示して送ります。Rust 経路では MouthSpike が固定時に voice caption を参照音声に置き換えます。公式経路では `voice=karena` がサーバー側参照音声を選択し、voice-caption は送信しません。声探しを行う場合は `--voice-mode random` または `INTEGRATION_VOICE_MODE=random` を指定します。コマンドライン指定は環境変数より優先されます。ランダムモードでは Rust 経路は参照音声を使わずcaptionを維持し、mouth APIが各発話のseedを生成して応答します。公式経路もseedを発話ごとに変更します。起動時に現在のモードを表示し、stderrにはUnicodeエスケープした実際の `/speak` JSONボディ（tokenを含まない）を診断用に出力します。応答後の `[mouth]` 行にはモードと実際に使用されたseed・captionが表示されます。

### 参照音声の生成と配置

1. 同一PC上でトークン認証付きの Irodori ネイティブAPIを起動し、`IRODORI_TTS_TOKEN` を設定します。参照音声は合成音声のみを保存し、マイク録音は保存しません。以下は PowerShell の例です。トークンをコマンド履歴やファイルに書かないでください。
2. 次のコマンドで基準文を**参照音声なし**で合成し、既定の `%LOCALAPPDATA%\karena-desktop\reference.wav` に保存します。内容を試聴してから使用してください。リポジトリには追加しません。

```powershell
$dir = Join-Path $env:LOCALAPPDATA "karena-desktop"
New-Item -ItemType Directory -Force -Path $dir | Out-Null
$body = @{
    text = "こんにちは、けろ。カレナだよ。今日も一緒に頑張ろうね。"
    seed = [UInt64]371262051296519782
    voice_caption = "アニメっぽい元気で明るい女の子の声。少し高めだが高すぎない。"
    style_caption = "明るく元気に、親しみを込めて話す。好きな人と話すときは少し甘く、照れたような柔らかさが混じる。"
    response_format = "wav"
} | ConvertTo-Json -Compress
$headers = @{ Authorization = ("Bearer " + $env:IRODORI_TTS_TOKEN) }
Invoke-WebRequest "http://127.0.0.1:9880/v1/irodori/synthesize" -Method Post `
    -Headers $headers -ContentType "application/json; charset=utf-8" `
    -Body ([Text.Encoding]::UTF8.GetBytes($body)) -OutFile (Join-Path $dir "reference.wav")
```

3. Rust 経路で MouthSpike と Irodori を同じPC・同じファイルシステム上で起動します。別の場所を使う場合は MouthSpike の `IRODORI_TTS_REFERENCE_AUDIO` に両プロセスが読めるローカルの**絶対パス**を設定します。ファイルがない場合、固定モードはエラー（口APIは503）となり、無言で別の声には切り替わりません。`IRODORI_TTS_REFERENCE_AUDIO=none` は Rust 経路で参照音声を明示的に無効化し、caption に戻します。公式経路ではこのローカル参照音声設定を使わず、サーバー側の `voices/karena.wav` を `IRODORI_TTS_VOICE=karena` で選択します。
4. 統合コンソールの既定 `fixed` で「カレナ、こんにちは」「今日はいい天気だね」「また明日ね」など異なる文章を発話し、応答を聞き比べます。Rust 経路の口ログでは `referenceAudio: true`、固定seed、style captionを、公式経路では `apiMode: official`、endpoint、voice、固定seed、style captionを確認します。次に `--voice-mode random` で起動し、Rust 経路では `referenceAudio: false`、両経路でランダムseedになることを確認します。実際の声色の安定性は実機での聴取が必要です。

採用理由: 対象の [Irodori-Rust の native API 実装](https://github.com/HELPMEEADICE/Irodori-Rust/blob/9370067e990805fe9af3a9067979022bc5b71a3f/src/server.rs) は `reference_audio` にサーバー側ローカルパスを受け付け、参照音声と `voice_caption` の併用を拒否します。そのため native API に参照パスと style caption を送り、voice caption は省略します（口API応答の `voiceCaption` は空文字）。グローバルな参照音声切替ではなく発話ごとの指定を使うため、固定とランダムを安全に切り替えられます。

合成ごとに実際に送った caption と seed を口のログに出します。声探しでは `--seed random` または `IRODORI_TTS_SEED=random` を指定します。気に入った声のseedを記録し、`IRODORI_TTS_SEED`、CLIの `--seed`、またはAPIの `seed` に整数で指定して固定できます。同じseedでも文章・モデル・サーバー環境が異なると完全に同じ音声になるとは限りません。captionはログに表示されるため、秘密情報を含めないでください。

統合コンソールの `[mouth]` 再生ログにも、口APIが返す実際の seed と caption をJSONで表示します。日本語captionはログ上では `\uXXXX` にエスケープされますが、JSONとして読み取ると元の文字列に戻ります。

脳のトークンストリーミングは既定で有効です。確定文を同じ `POST /speak` のNDJSON本文へ逐次送り、口側で1発話として扱います。先頭行は通常の `SpeakRequest`（最初の文と声設定）、以降は1行1文のJSON文字列、本文の終了が発話の終了です。声設定は最初に一度だけ解決し、前の文の再生中に次の文を先行合成します。生成待ち・合成待ちの間もガードを保持し、最後の再生終了後に猶予を適用します。生成途中で失敗した場合はそれ以降の文を追加せず、送信済みの文の再生を完了し、エラーと生成済みの部分履歴を残します。通常のJSONによる `/speak` も従来どおり使えます。この変更後は MouthSpike と統合コンソールの両方を再起動してください。

`[response]` の `first voice` と `[total]` は、口側で記録した最初の再生開始時刻と発話終了時刻の差です。全チャンクの合成時間合計や、後続文の待ち時間は加算しません（合成時間合計は `[mouth]` に表示）。実際の音声デバイスからの出音にはデバイス側の遅延が加わります。`INTEGRATION_BRAIN_STREAMING=0` で従来の全文生成後の合成に戻せます。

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

1. EyeSpike、MouthSpike、Irodori-TTS、llama-server を起動し、MouthSpike の `127.0.0.1:9878`、EyeSpike の `127.0.0.1:9877`、llama-server の `127.0.0.1:8080` が外部に公開されていないことを `Get-NetTCPConnection -State Listen` で確認します。Irodori-TTS も `127.0.0.1` にだけ公開します。
2. EyeSpike の画面でカメラを ON にし、環境変数とモデルパスを設定して統合コンソールを起動します。マイク使用中表示と `Ctrl+Shift+F9` によるミュート／解除を確認します。
3. 「カレナ、こんにちは」と話し、VAD 区切り、認識テキスト・時間、ウェイクワード判定、応答、合成・再生、発話終了から再生開始までのレイテンシが時系列で表示されることを確認します。再生中に話し、発話中ガードによる認識破棄ログも確認します。発話 ID は認識・応答・再生ログ間で対応します。
4. 別コンソールで `dotnet run --project IntegrationConsole -c Release -- --capture-eye` を実行し、解像度と取得時間・往復時間が表示され、画像が保存・表示・ログ出力されないことを確認します。OFF 状態では EyeSpike が `409` を返すことを確認します。
5. MouthSpike を一度停止しても耳のマイク入力・認識が継続し、再起動後に応答が再開することを確認します。最後にログと出力を点検し、トークン、画像、音声サンプルが含まれないことを確認します。
6. 「カレナ」と話して短い人格に沿った返事を聞き、30秒以内にウェイクワードなしで続けて話します。期限切れ後はウェイクワードが再び必要であること、数分の無音で応答しないこと、再生音を拾って自己応答しないことを確認します。対応する画像モデル使用時は「見て」と依頼した場合だけカメラ取得されることも確認します。耳・口・脳の同時稼働時の VRAM と応答速度を実機で確認し、画像生成時は脳を停止して VRAM を空けます。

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

`MouthSpike` は Irodori-TTS サーバーから WAV 応答を取得して NAudio で再生する CLI です。既定の Rust 経路は `/v1/irodori/synthesize`、`IRODORI_TTS_API_MODE=official` は公式 OpenAI 互換 `/v1/audio/speech` を使用します。テキストは FIFO キューで処理され、1つの発話が再生されるまで次の合成・再生を開始しません。発話中ガードの期限は音声の長さと猶予時間を加算し、開始・延長・終了をログに出します。合成クライアントと再生器はインターフェースで差し替えられるため、テストはサーバーや音声デバイスなしで実行できます。

既定では[Irodori-Rust `9370067`](https://github.com/HELPMEEADICE/Irodori-Rust/tree/9370067e990805fe9af3a9067979022bc5b71a3f) のネイティブ `POST /v1/irodori/synthesize` を使います。同サーバーの[`src/server.rs`](https://github.com/HELPMEEADICE/Irodori-Rust/blob/9370067e990805fe9af3a9067979022bc5b71a3f/src/server.rs) はネイティブルートの `text` をそのまま合成リクエストにし、[`src/engine.rs`](https://github.com/HELPMEEADICE/Irodori-Rust/blob/9370067e990805fe9af3a9067979022bc5b71a3f/src/engine.rs) は `seed` を初期ノイズとサンプリングへ、captionをVoice/Style条件へ渡します。公式 Irodori-TTS-Server を使う場合は `IRODORI_TTS_API_MODE=official` を指定します。ログには `apiMode`（`rust` / `official`）、実際の endpoint、voice、seedの `seedMode`（`fixed` / `random`）、captionの送信有無と値を表示します。

同じ入力・seed・captionをCLIと口APIで指定した場合、`dotnet test MouthSpike.Tests -c Release` の `Speak_DefaultSettingsUseSameNativePayloadAsDirectClient` が両入口の送信先と完全なリクエストpayloadが一致することを確認します。実際のサーバーで生成音声が安定するかは、同じ本番サーバー/GPUへ同一JSONを2回送信して、返却WAVをハッシュ比較します（PowerShell、トークンは環境変数から読み込み、WAVは一時フォルダーへ保存します）。これはCLIと口APIが共通で使用するネイティブ合成APIを直接検証します。

```powershell
$uri = "http://127.0.0.1:9880/v1/irodori/synthesize"
$body = @{
    text = "こんにちは、カレナ。"
    seed = [UInt64]371262051296519782
    voice_caption = "アニメっぽい元気で明るい女の子の声。少し高めだが高すぎない。"
    style_caption = "明るく元気に、親しみを込めて話す。好きな人と話すときは少し甘く、照れたような柔らかさが混じる。"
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
$env:IRODORI_TTS_TOKEN = "<locally configured token>"
$env:IRODORI_TTS_MODEL = "<model name accepted by the server>" # Only for official mode; defaults to irodori-tts
$env:IRODORI_TTS_URL = "http://127.0.0.1:9880/"
$env:IRODORI_TTS_VOICE = "default"
dotnet run --project MouthSpike -c Release -- "こんにちは、カレナ。" "続けてもう一度話します。"
```

4. 声色と雰囲気を指定し、同じ seed で複数回合成して声の再現性を比較します。

```powershell
dotnet run --project MouthSpike -c Release -- --voice-caption "元気な女の子の声。高すぎず、少し高め。" --style-caption "明るく元気に、親しみを込めて話す。" --seed 42 "こんにちは、カレナ。" "続けてもう一度話します。"
```

`--voice-caption`、`--style-caption`、`--seed` はそれぞれ環境変数 `IRODORI_TTS_VOICE_CAPTION`、`IRODORI_TTS_STYLE_CAPTION`、`IRODORI_TTS_SEED` でも指定でき、CLI が優先されます。固定モードで参照音声を使う場合、voice caption は送信されません。seed は 0～18446744073709551615 の整数、または発話ごとに生成する `random` です。未指定の場合は決定済みの固定seedを使います。ランダム探索を行う場合は `--seed random` を付けてください。API の優先順位は上記「会話モードと声の調整」を参照してください。同じ seed でも文章やモデル、サーバー環境によって音声が完全に一致するとは限りません。発話テキストが `--` で始まる場合は、オプションの後に `--` を置いてください。

5. 2文とも順番どおり再生されること、ログに `speech guard entered`、`speech guard extended`、`speech guard exited` が出ることを確認します。音声終了後の猶予中は `IsSpeaking` が true となり、期限後は false になります。サーバー接続失敗時はアドレス、API パス、トークン、モデル名を確認してください。

## Phase 0: 目スパイク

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
