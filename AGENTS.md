# AGENTS.md

## プロジェクト概要

`karena-desktop` はローカル動作のブラウザー優先会話アプリです。主 UI は `IntegrationConsole` が `127.0.0.1:9879` で配信し、`ChatApp` は比較用の別 WPF クライアントです。`Bridge` は任意の UTF-8 NDJSON transport を提供します。

Phase 0 スパイク由来の各 project は現在も統合経路の依存先です。`EarSpike` は音声認識部品、`MouthSpike` は音声合成・再生 API、`EyeSpike` / `EyeSpike.Core` はカメラ取得を提供します。名前に “Spike” が含まれることだけを理由に削除・移動しないでください。

## 構成と運用上の制約

- ローカル HTTP service は `127.0.0.1` のみに bind し、bearer-token 認証を必須にします。外部 interface や origin へ公開しないでください。
- 文字コードはテキスト・protocol とも UTF-8 に統一します。Bridge mode の stdout は protocol 専用にし、診断ログは stderr に出します。
- Bridge transport は file lock で単一起動を保証し、発話 ID を重複排除し、60秒より古い記録を破棄します。
- `IntegrationConsole` 起動後はマイク入力を継続取得します。使用中表示とミュート hotkey を維持し、音声サンプルは保存しないでください。カメラ取得は明示的な opt-in とし、画像を保存しないでください。
- モデル、生成 asset、実行時メモリ、ローカル設定、credential、token をリポジトリに入れないでください。
- ユーザー固有の persona、voice、認識語彙はローカル設定とし、共有ドキュメントや実装の固定設定に含めないでください。
- 外部コード、skill、model、custom node を追加する前に出どころ・コード・通信先・権限を確認してください。
- 検証対象ハードウェアは Windows 11 / Ryzen 9 9950X3D / Radeon RX 9070 XT (16 GB) / RAM 64 GB です。GPU runtime は Vulkan 前提で、CUDA が使えるとは限りません。Windows 実機検証なしにハードウェア依存の動作を確認済みとしないでください。

## ドキュメントと作業方針

- README の現行手順はブラウザー優先構成と推奨する公式 TTS / IQ3_M llama-server 設定を説明します。推奨構成とプログラムの fallback を明確に区別してください。
- Phase 0/1 の節は過去の検証記録です。技術的な検証方法は保持し、個人名・voice の嗜好・credential は除いてください。
- 作業は小さく検証可能な単位にします。API 変更は実装と同時に文書化し、動作変更には対象テストを実行してください。
