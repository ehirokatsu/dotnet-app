# OMMSのIAM Roles Anywhere認証

## AWS設定と画面付き確認手順

[AWS設定資料（Word）](aws-bedrock-settings.docx) と [閲覧用PDF](aws-bedrock-settings.pdf) に、通常チャット・RAGのモデル、Roles AnywhereとIAM権限、原本S3、Knowledge Base、埋め込みとS3 Vectorsの現行設定・確認手順・画面写真をまとめています。2026年12月29日にAWSコンソールと読み取りAPIで確認し、実装基準は `416965c` です。[Markdown版](aws-bedrock-settings.md) と [設定値・ポリシー・画面写真](aws-bedrock-settings/) も同梱しています。

## 認証シーケンスの解説資料

[OMMSのAWS認証設計（PowerPoint）](aws-authentication-sequence.pptx) に、全体のシーケンス図、AWS・Mac・OMMSの担当範囲、対応するコード、一時認証情報の更新、障害時の確認方法をまとめています。実装基準はコミット `aae220c` です。補足説明と出典は各スライドのノートに記載しています。

## 構成

通常チャット・RAGは、Mac miniの証明書でAWSの一時認証情報を取得します。
AWS CLIプロファイル名は `omms-anywhere`、リージョンは東京です。
AWS Private CAは使用していません。Roles Anywhereの設定によって、既存のモデル・ナレッジベースやRAGセッションの有効期間が変わることはありません。

- IAMロール：`OMMSRolesAnywhereRuntime`
- 信頼アンカー：`OMMS-MacMini-CA`
- Roles Anywhereプロファイル：`OMMS-MacMini-Runtime`
- 対象証明書のSubject CN：`omms-mac-mini`
- 一時認証情報の要求期間：1時間。SDKが必要に応じて再取得します。
- CA証明書：約10年、アプリ用証明書：発行から365日。
- アプリ用証明書自体の自動更新は設定していません。

## サーバー内のファイル

以下はリポジトリ外の、所有者だけがアクセスできるフォルダです。

| 場所 | 用途 |
| --- | --- |
| `~/.aws/config` の `profile omms-anywhere` | 認証ヘルパーの呼び出し設定 |
| `~/.aws/omms-roles-anywhere/runtime/omms-cert.pem` | Mac mini用証明書 |
| `~/.aws/omms-roles-anywhere/runtime/omms-key.pem` | アプリの秘密鍵。AWSへ送信しない |
| `~/.aws/omms-roles-anywhere/bin/aws_signing_helper` | AWS公式認証ヘルパー |
| `~/.aws/omms-roles-anywhere/ca-offline/` | 認証局の証明書と秘密鍵。通常のアプリ実行には不要 |
| `~/.aws/omms-roles-anywhere/aws-resources.json` | 作成したリソースのARN |
| `~/.aws/omms-roles-anywhere/runtime-permissions.json` | 実行権限の控え |
| `~/.aws/omms-roles-anywhere/role-trust.json` | 証明書と信頼アンカーを限定した信頼ポリシー |

秘密鍵は現在、パスフレーズなしのPEMファイルを所有者読み書き専用（0600）で保存しています。
`ca-offline` という名前のフォルダも、初期設定時点ではMac内にあります。実際にオフライン保管済みという意味ではありません。
CA秘密鍵は更新用の署名に使用するため、別の暗号化媒体などへバックアップし、安全にオフライン保管してください。
CAのバックアップがない状態で削除しないでください。アプリ用秘密鍵はMac miniに残します。
CA秘密鍵をアプリから読み込む設定はありません。

## 起動と確認

```sh
aws sts get-caller-identity --profile omms-anywhere
dotnet run --launch-profile http
```

接続確認では `assumed-role/OMMSRolesAnywhereRuntime/…` が表示されます。
http/httpsの起動プロファイルで `AWS_PROFILE=omms-anywhere` を設定し、古いBearerトークンや環境変数のアクセスキーを空にしています。
VS Codeで実行するときも、同じ起動プロファイルを使用してください。
`--no-launch-profile`、発行済みDLL、別サーバーで起動する場合は、ホスト側で `AWS_PROFILE=omms-anywhere` を指定し、古いアクセスキー関連の環境変数を解除してください。
証明書やヘルパーのファイルは、別の端末へGit経由では配布されません。

元の管理用 `omms-rag` プロファイルは残しています。IAMやRoles Anywhereの管理が必要な場合だけ、管理者が `aws login --profile omms-rag --remote` でログインしてください。
OMMS実行ロールにはIAM管理権限を付与していません。RAG参照資料管理のため、既存バケットの `documents/` 内に限定したS3の一覧・取得・アップロード・削除権限と、対象KBのデータソース参照・同期権限を追加しています。詳細は [RAG参照資料管理](bedrock-documents.md) を参照してください。

## 権限

信頼ポリシーは、作成した信頼アンカーのARN・AWSアカウント・証明書のSubject CN・Issuer CNを条件にしています。
実行権限は現在のJP/GLOBAL Nova 2 Lite推論プロファイルと、KB `H8NYQHXGSO` の検索に限定しています。
現在のRAGは `Retrieve` と `Converse`（`InvokeModel` 権限）を使用し、AWSの会話セッションには依存しません。旧方式の `RetrieveAndGenerate` 権限は現在の処理では使用しません。

`bedrock:RetrieveAndGenerate` 自体はリソースレベルの制限に対応していないため `Resource: "*"` と東京リージョン条件を指定し、`bedrock:Retrieve` とモデル実行権限を対象リソースに限定しています。
使用中のGLOBALプロファイルを確認するための `bedrock:GetInferenceProfile` 許可も残しています。現行のRAGサービスは生成前にこのAPIを明示的には呼び出しません。
モデルやKBを変更する場合は、管理者が権限ポリシーも更新する必要があります。

## 証明書の有効期限

```sh
openssl x509 -in "$HOME/.aws/omms-roles-anywhere/runtime/omms-cert.pem" -noout -dates
```

期限前に、同じCAで同じSubjectの新しいアプリ用証明書を発行します。
鍵も更新する場合は、新しい鍵と証明書の組み合わせを検証してから、OMMS停止中に差し替えてください。
同じCA・同じSubject条件を満たす場合、通常は信頼アンカーの作り直しは不要です。
CA自体を変更する場合は、AWS側の信頼設定も変更します。

## 失効・緊急停止

アプリ用秘密鍵の漏えいが疑われる場合は、まずOMMSを停止し、管理者がRoles Anywhereプロファイルまたは信頼アンカーを無効化して新規発行を止めます。
既発行の一時認証情報は別途IAMロールのアクティブセッション失効等で対処してください。プロファイル無効化だけで即時無効になるとは限りません。
証明書のCRL運用・自動更新・Keychain保管は、この初期導入には含めていません。

## 参考

- https://docs.aws.amazon.com/rolesanywhere/latest/userguide/credential-helper.html
- https://docs.aws.amazon.com/rolesanywhere/latest/userguide/trust-model.html
