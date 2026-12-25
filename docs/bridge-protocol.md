# ブリッジプロトコル（Phase 0）

PC と VM 間の常時 SSH 接続上で NDJSON を送る。SSH の認証・ホスト鍵検証、接続の確立・監視・再接続、送受信先のアプリケーションは呼び出し側の責任であり、このライブラリには含まれない。SSH の標準出力はプロトコル専用にし、ログは別経路に送る。

## フォーマット

UTF-8（BOM なし）で、1 行に JSON オブジェクト 1 個を送る。送信は LF で終端し、受信は LF / CRLF を受け付ける。JSON 内の改行はエスケープする。文字コードをコンソールのコードページから推測しない。

```json
{"id":"4a3265f1-bfab-4d15-9c84-ed9f91e829ac","timestamp":"2026-01-01T00:00:00Z","direction":"ear","text":"カレナ、こんにちは","metadata":{"expression":"笑顔","caption":"こんにちは"}}
```

| フィールド | 必須 | 内容 |
|---|---|---|
| `id` | はい | 発話ごとに生成する空でない UUID。同じ発話の再送時は ID とタイムスタンプを変えない |
| `timestamp` | はい | 発話作成時刻。ISO 8601 / RFC 3339 形式、`Z` または `+09:00` のようなオフセット必須 |
| `direction` | はい | `ear` は PC→VM、`mouth` は VM→PC |
| `text` | はい | 空白のみでない発話テキスト |
| `metadata` | いいえ | オブジェクト。`expression` や `caption` 等を格納可能 |

プロパティ名は大文字小文字を区別する。同一名のプロパティが複数ある行、不正な JSON、必須値や方向が不正な行は無視する。不明なプロパティは無視する。不正な UTF-8 は置換せずエラーとして接続を終了する。

## 受信・単一起動

受信側の時計で `timestamp` が **60 秒より古い**行、および時計ずれ対策として **60 秒より未来**の行を破棄する。両端の時計を同期すること。境界のちょうど 60 秒は受理する。受信方向が期待と異なる行も破棄する。

同一セッション内では受理済み ID を記憶して重複を破棄し、元のタイムスタンプが鮮度範囲外になったら削除する。ID とタイムスタンプの組は不変とする。記憶はプロセス内のみで、再起動後の再送に対する永続的な重複排除は保証しない。このプロトコルには ACK、永続キュー、配送・処理の完了保証はない。

同じ端点の全インスタンスは、削除・置換されない同一のロックファイルパスを `BridgeSession` に指定する。保持中の別インスタンスは `IOException` で開始に失敗する。PC と VM はそれぞれローカルなロックを使う。共有ディレクトリで異なるパスや削除・置換されたファイルを使うと排他は保証されない。ロックファイルへのアクセスを実行ユーザーに制限すること。

## 利用方法

`Bridge/Bridge.csproj` を参照する。確立済み SSH の受信バイトストリームと送信バイトストリームを `Utf8LineTransport` に渡し、PC 側では受信方向を `mouth`、VM 側では `ear` に設定する。`SendAsync` は逆方向のみを送信し、`ReceiveAsync` は不正・期限切れ・重複行を読み飛ばして次の発話を返す。EOF では `null` を返す。

```csharp
using Bridge;

using var transport = new Utf8LineTransport(sshOutput, sshInput);
using var session = new BridgeSession(lockPath, transport, incomingDirection: "mouth");
await session.SendAsync(new Utterance {
    Id = Guid.NewGuid(), Timestamp = DateTimeOffset.UtcNow,
    Direction = "ear", Text = "カレナ、こんにちは"
}, cancellationToken);
var reply = await session.ReceiveAsync(cancellationToken);
```

ストリームの所有権は呼び出し側に残る。セッションを破棄する前に送受信をキャンセルし、完了を待つこと。処理中の `Dispose` は失敗しロックを保持する。書き込みのキャンセルや I/O エラー後は行が途中まで送られている可能性があるため、接続を破棄して再確立する。`IUtteranceTransport` により SSH なしのテストも可能。

```sh
dotnet test Bridge.Tests/Bridge.Tests.csproj -c Release
```
