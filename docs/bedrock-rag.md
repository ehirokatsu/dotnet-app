# Bedrock RAG（評価用）

`/bedrock-rag` は登録・同期済みのKnowledge Baseに `RetrieveAndGenerate` を送信します。
原本のアップロード・閲覧・削除・同期は、[RAG参照資料管理](bedrock-documents.md)（`/bedrock-documents`）で行います。AWS権限変更は管理者の初期設定として行います。

## 設定

`BedrockRag:KnowledgeBaseId` と `BedrockRag:ModelArn` を設定します。
初期設定は東京の `H8NYQHXGSO`、コンソールで動作確認済みのGLOBAL Nova 2 Lite推論プロファイルです。
GLOBALの処理先は日本国内に限定されません。国内限定が必要なら、JPプロファイルのRAG対応・権限を別途確認して変更します。

## 認証

通常チャット・RAGともに、IAM Roles Anywhereの `omms-anywhere` プロファイルを使用します。
`Properties/launchSettings.json` のhttp/httpsプロファイルで `AWS_PROFILE` を指定し、古いBedrock Bearerトークンは空にしています。
AWS SDKが `~/.aws/config` の `credential_process` を使い、証明書でOMMS専用ロールの一時認証情報を取得・更新します。

```sh
aws sts get-caller-identity --profile omms-anywhere
dotnet run --launch-profile http
```

初期設定がない別の端末では、[Roles Anywhereの運用手順](aws-roles-anywhere.md)に従い、管理者がプロファイルを準備してください。
元の `omms-rag` は管理作業用の対話ログインとして残しています。アプリの日常運用には使いません。
秘密鍵・証明書・認証キャッシュはリポジトリの外に置きます。公開鍵の証明書だけをAWSの信頼アンカーへ登録します。
実行ロールは対象KBのRetrieveとRetrieveAndGenerate、設定されたNovaモデルのInvokeModelを許可します。
KB専用サービスロールと、OMMSの実行ロールは別です。

公式：
- https://docs.aws.amazon.com/bedrock/latest/userguide/api-keys-use.html
- https://docs.aws.amazon.com/bedrock/latest/APIReference/API_agent-runtime_RetrieveAndGenerate.html

## 回答生成

生成プロンプトで日本語回答と検索文書に基づく回答を指定しています。根拠が不足する場合も日本語で案内します。
検索結果・質問・引用書式のプレースホルダーを保持し、参照元を取得します。

## コストと制限

各送信で検索・埋め込み・生成等の料金が発生します。作成済みベクトルの保存料は別です。
SDKの自動再送は無効、検索5件、最大出力800トークンを初期設定とします。
これらは総額・残クレジットのハード上限ではありません。AWS予算通知・残高確認が別途必要です。
質問・回答・参照元とAWSのセッションIDをRAG専用テーブルへ保存します。履歴は最終更新から3日間表示し、期限切れデータはアプリ起動時や履歴取得時に削除します。本文はアプリログへ出力しません。

- `/bedrock-rag`：新規会話。AWSが返したセッションIDを次の質問へ引き継ぎます。
- `/bedrock-rag-history`：会話一覧・再開・削除。参照元の抜粋も回答ごとに保持します。
- OMMSの保存期限とAWSのセッション有効期間は別です。AWSで継続要求が拒否された場合は、履歴を残して新規会話を案内します。自動で新規セッションに切り替えて再検索することはありません。
- 履歴保存に失敗した場合は、画面上の「保存を再試行」でDB保存だけをやり直します。AWSへ再送しません。
- 以前の単発RAG検索は保存していなかったため、過去分を履歴へ復元することはできません。
GoogleやAWS上の既存機能のログ設定を変更するものではありません。
ログイン認証のない現行PoCはローカル・単独利用を前提とします。
参照元はS3 URIと文書抜粋の表示のみで、原本の公開・署名URL発行・ダウンロードは行いません。
