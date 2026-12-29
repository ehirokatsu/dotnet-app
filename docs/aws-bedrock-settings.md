# OMMSのAWS設定と確認手順

OMMSのAWS設定と確認手順

Bedrockチャット・RAGチャット

確認日：2026年12月29日（日本時間）

対象アカウント：274501002328　　AWS接続リージョン：東京 ap-northeast-1

実装基準：dotnet-app コミット 416965c（RAGチャットの会話履歴管理を変更）

本書は、現行AWSコンソールの画面、読み取りAPI、OMMSの設定・ソースを照合した設定資料です。各項目の確認場所、設定値、再設定時の入力内容を記載しています。過去の作成操作を撮影した作業記録ではありません。今回の確認ではAWSの設定変更、同期実行、モデル呼び出しを行っていません。

画面写真A01〜A14は、対応する設定を説明する本文中に掲載しています。長いARNやポリシーは本文の設定表と同梱JSONで確認できます。秘密鍵・アクセスキー・認証トークン・資料本文は収録していません。

## 全体構成図：サービスの関係とデータの流れ

![サービスの関係とデータの流れ](aws-bedrock-settings/diagrams/aws-services-overview.png)

実線は要求・応答または処理方向、破線は信頼・許可。RAGは①検索質問の書換え（追質問のみ）→②KB検索→③回答生成の順に処理します。

## 1. 全体構成と設定の分担

| 用途 | AWS側で使うもの | OMMSから呼ぶAPI |
| --- | --- | --- |
| 通常チャット | JP Amazon Nova 2 Liteの推論プロファイル | Converse |
| RAGの質問書き直し・回答生成 | GLOBAL Amazon Nova 2 Liteの推論プロファイル | Converse |
| RAGの文書検索 | Knowledge Base H8NYQHXGSO、Titan埋め込み、S3 Vectors | Retrieve |
| RAG原本管理・同期 | S3 documents/、KBのS3データソース | S3一覧・取得・保存・削除、StartIngestionJob等 |
| 共通認証 | IAM Roles Anywhere、OMMS専用IAMロール | 証明書を使って一時認証情報を取得 |

共通の認証経路は、Macの証明書 → 信頼アンカー → Roles Anywhereプロファイル → OMMSRolesAnywhereRuntimeの一時認証情報 → AWS APIです。会話履歴はOMMSのDBに保存し、AWSの会話セッションIDには依存しません。

RAGの取り込みは、S3原本 → 文書解析・分割 → Titanで埋め込み → S3 Vectorsへ保存、検索時は質問の埋め込みで索引を検索してからNovaで回答します。原本バケットとベクトルバケットは別物です。

| 設定する場所 | 設定内容 |
| --- | --- |
| IAM / IAM Roles Anywhere | どの証明書で、どのIAMロールを引き受け、何のAWS操作を許可するか |
| S3 / Bedrock Knowledge Bases | 原本の保存先、取り込み対象、埋め込みモデル、ベクトル索引、KBサービスロール |
| Bedrockの推論プロファイル | 利用するモデル・処理先の範囲。JP/GLOBALはAWSのシステム定義を選択して使う |
| OMMSの設定・コード | 利用するモデルID・KB ID、検索件数、履歴送信量、回答上限、保持期間 |

## 2. 通常チャットとRAGの生成モデル

参考：[クロスリージョン推論](https://docs.aws.amazon.com/bedrock/latest/userguide/cross-region-inference.html)

### 2.1 通常チャットはJP Nova 2 Lite

| 項目 | 現行設定 |
| --- | --- |
| 確認画面 | Amazon Bedrock → 従来のコンソール → 推論プロファイル → システム定義 → JP Amazon Nova 2 Lite |
| モデル | amazon.nova-2-lite-v1:0 |
| 推論プロファイルID | jp.amazon.nova-2-lite-v1:0 |
| 推論プロファイルARN | arn:aws:bedrock:ap-northeast-1:274501002328:inference-profile/jp.amazon.nova-2-lite-v1:0 |
| 状態 / タイプ | アクティブ / システム定義 |
| 送信先 | 東京 ap-northeast-1、大阪 ap-northeast-3 |
| OMMS側の指定 | appsettings.json の Bedrock:ModelId |

このシステム定義プロファイルを新しく作成するのではなく、表示されているIDをOMMSへ指定します。通常チャットは登録資料を検索しません。IAM実行ロールのbedrock:InvokeModel許可で利用します。

**画面写真 A01　通常チャット用 JP推論プロファイル**

![A01 通常チャット用 JP推論プロファイル](aws-bedrock-settings/screenshots/16-jp-inference-profile.jpg)

JP Amazon Nova 2 Lite、ID jp.amazon.nova-2-lite-v1:0、送信先が東京・大阪であることを確認する。　確認日：2026年12月29日。

[AWSコンソール](https://ap-northeast-1.console.aws.amazon.com/bedrock/home?region=ap-northeast-1#/inference-profiles/jp.amazon.nova-2-lite-v1:0)

パンくず：AWSコンソール → Amazon Bedrock（東京） → 従来のコンソール → 推論プロファイル → システム定義 → JP Amazon Nova 2 Lite

### 2.2 RAGの生成はGLOBAL Nova 2 Lite

| 項目 | 現行設定 |
| --- | --- |
| 確認画面 | 推論プロファイル → システム定義 → GLOBAL Amazon Nova 2 Lite |
| モデル | amazon.nova-2-lite-v1:0 |
| 推論プロファイルID | global.amazon.nova-2-lite-v1:0 |
| 推論プロファイルARN | arn:aws:bedrock:ap-northeast-1:274501002328:inference-profile/global.amazon.nova-2-lite-v1:0 |
| 状態 / タイプ | アクティブ / システム定義 |
| 送信先 | サポートされる商用AWSリージョン。日本国内には限定されない |
| OMMS側の指定 | appsettings.json の BedrockRag:ModelArn |

東京のエンドポイントへ接続していても、GLOBALの生成処理先が東京になるとは限りません。RAGでは検索質問の書き直しと回答生成の両方に同じGLOBALプロファイルを使います。KBに設定する埋め込みモデルとは別の設定です。

**画面写真 A02　RAG回答用 GLOBAL推論プロファイル**

![A02 RAG回答用 GLOBAL推論プロファイル](aws-bedrock-settings/screenshots/14-global-inference-profile.jpg)

GLOBAL Amazon Nova 2 Lite、ID global.amazon.nova-2-lite-v1:0、送信先が商用AWSリージョンであることを確認する。　確認日：2026年12月29日。

[AWSコンソール](https://ap-northeast-1.console.aws.amazon.com/bedrock/home?region=ap-northeast-1#/inference-profiles/global.amazon.nova-2-lite-v1:0)

パンくず：AWSコンソール → Amazon Bedrock（東京） → 従来のコンソール → 推論プロファイル → システム定義 → GLOBAL Amazon Nova 2 Lite

## 3. 共通認証：IAM Roles Anywhere

参考：[IAM Roles Anywhereの信頼モデル](https://docs.aws.amazon.com/rolesanywhere/latest/userguide/trust-model.html)

### 3.1 信頼アンカーにCAの公開証明書を登録

| 項目 | 現行設定 |
| --- | --- |
| 確認画面 | IAM → ロール → ロール（任意の場所）→ 信頼アンカー → OMMS-MacMini-CA |
| 名前 | OMMS-MacMini-CA |
| タイプ | Certificate bundle |
| 状態 | 有効 |
| 信頼アンカーARN | arn:aws:rolesanywhere:ap-northeast-1:274501002328:trust-anchor/a95cf665-61ec-4308-b2ac-96930e4a1712 |
| CAのIssuer / Subject CN | OMMS Local Root CA |
| CRL distribution point revocation | 無効 |
| 証明書期限の通知設定 | CA・エンドエンティティ証明書とも45日前、Allチャネルで有効 |

再設定時は「信頼アンカーを作成」で外部CAの証明書バンドルを選び、CAの公開証明書を登録して有効にします。この構成ではAWS Private CAを作成していません。Macの秘密鍵やCA秘密鍵をこの画面へ登録するものではありません。

**画面写真 A03　信頼アンカー OMMS-MacMini-CA**

![A03 信頼アンカー OMMS-MacMini-CA](aws-bedrock-settings/screenshots/08-trust-anchor.jpg)

Certificate bundleを使用し、信頼アンカーが有効であることを確認する。登録対象はCAの公開証明書である。　確認日：2026年12月29日。

[AWSコンソール](https://ap-northeast-1.console.aws.amazon.com/rolesanywhere/home/trustanchors/a95cf665-61ec-4308-b2ac-96930e4a1712?region=ap-northeast-1)

パンくず：AWSコンソール → IAM → ロール → ロール（任意の場所） → 信頼アンカー → OMMS-MacMini-CA（東京）

### 3.2 Roles Anywhereプロファイルから実行ロールを選択

| 項目 | 現行設定 |
| --- | --- |
| 名前 | OMMS-MacMini-Runtime |
| プロファイルARN | arn:aws:rolesanywhere:ap-northeast-1:274501002328:profile/03f2579d-d84f-4dde-9059-84066b57437b |
| 状態 | 有効 |
| 最大セッション時間 | 1時間（3600秒） |
| 許可するIAMロール | arn:aws:iam::274501002328:role/OMMSRolesAnywhereRuntime |
| カスタムロールセッション名 | Not accepted |
| プロファイルのマネージドポリシー | アタッチなし |
| Trusted identity propagation | Disabled |
| 証明書属性のマッピング | Issuer: *、Subject: *、SAN: DNS / URI / Name/* |

再設定時は同じRoles Anywhere画面で「プロファイルを作成」を選び、上記ロールを追加し、最大セッション時間を1時間にします。AWS上のプロファイル名OMMS-MacMini-Runtimeと、MacのCLIプロファイル名omms-anywhereは別の名称です。ロール自身の最大セッション時間も1時間です。

**画面写真 A04　Roles Anywhereプロファイル**

![A04 Roles Anywhereプロファイル](aws-bedrock-settings/screenshots/04-roles-anywhere-profile.jpg)

OMMS-MacMini-Runtimeが有効、最大セッション時間が1 hour、対象ロールがOMMSRolesAnywhereRuntimeであることを確認する。　確認日：2026年12月29日。

[AWSコンソール](https://ap-northeast-1.console.aws.amazon.com/rolesanywhere/home/profiles/03f2579d-d84f-4dde-9059-84066b57437b?region=ap-northeast-1)

パンくず：AWSコンソール → IAM → ロール → ロール（任意の場所） → プロファイル → OMMS-MacMini-Runtime（東京）

### 3.3 IAM実行ロールの信頼関係と許可を設定

| 項目 | 現行設定 |
| --- | --- |
| IAMロール名 | OMMSRolesAnywhereRuntime |
| ARN | arn:aws:iam::274501002328:role/OMMSRolesAnywhereRuntime |
| 最大セッション時間 | 1時間 |
| 許可ポリシー | OMMSBedrockRuntime（カスタマーインライン） |
| 信頼するサービス | rolesanywhere.amazonaws.com |
| 信頼側のアクション | sts:AssumeRole、sts:TagSession、sts:SetSourceIdentity |
| Subject CN条件 | aws:PrincipalTag/x509Subject/CN = omms-mac-mini |
| Issuer CN条件 | aws:PrincipalTag/x509Issuer/CN = OMMS Local Root CA |
| アカウント条件 | aws:SourceAccount = 274501002328 |
| アンカー条件 | aws:SourceArn = 上記信頼アンカーARN |

確認場所はIAM → ロール → OMMSRolesAnywhereRuntimeです。「信頼関係」は証明書から誰がこのロールを引き受けられるか、「許可」は引き受けた後に何ができるかを定義します。再設定には同梱runtime-trust-current.jsonとruntime-permissions-current.jsonを使い、ARNが対象環境と一致することを確認します。

**画面写真 A05　OMMS実行ロールの許可ポリシー**

![A05 OMMS実行ロールの許可ポリシー](aws-bedrock-settings/screenshots/06-runtime-policy.jpg)

OMMSRolesAnywhereRuntimeにインラインポリシーOMMSBedrockRuntimeが設定されていることを確認する。　確認日：2026年12月29日。

[AWSコンソール](https://us-east-1.console.aws.amazon.com/iam/home?region=us-east-1#/roles/details/OMMSRolesAnywhereRuntime?section=permissions)

パンくず：AWSコンソール → IAM（グローバル） → ロール → OMMSRolesAnywhereRuntime → 許可 → OMMSBedrockRuntimeを展開

**画面写真 A06　実行ロールの信頼関係**

![A06 実行ロールの信頼関係](aws-bedrock-settings/screenshots/07-runtime-trust.jpg)

rolesanywhere.amazonaws.comを信頼し、Subject CN・Issuer CN・アカウント・信頼アンカーARNで制限する。全文は添付JSONに保存している。　確認日：2026年12月29日。

[AWSコンソール](https://us-east-1.console.aws.amazon.com/iam/home?region=us-east-1#/roles/details/OMMSRolesAnywhereRuntime?section=trust_relationships)

パンくず：AWSコンソール → IAM（グローバル） → ロール → OMMSRolesAnywhereRuntime → 信頼関係

### 3.4 実行ロールの許可内容

| Statement名 | 許可アクション | 目的・制限 |
| --- | --- | --- |
| InvokeConfiguredProfiles | bedrock:InvokeModel | JP / GLOBAL Nova 2 Lite推論プロファイルを実行 |
| InvokeNovaThroughConfiguredProfiles | bedrock:InvokeModel | Nova基盤モデルを、指定した2プロファイル経由だけで実行 |
| RetrieveOMMSKnowledgeBase | bedrock:Retrieve | KB H8NYQHXGSOだけを検索 |
| GenerateKnowledgeBaseAnswer | bedrock:RetrieveAndGenerate | 現ポリシーに残る旧API用許可。現行RAGコードでは呼ばない |
| ReadRagInferenceProfile | bedrock:GetInferenceProfile | GLOBAL推論プロファイルの参照許可。現在のRAGサービスから明示的には呼ばない |
| ListRagSourceDocuments | s3:ListBucket | 原本バケットのdocuments/配下だけを一覧取得 |
| ManageRagSourceDocuments | s3:GetObject, s3:PutObject, s3:DeleteObject | documents/*の取得・保存・削除 |
| SyncRagSourceDocuments | bedrock:GetDataSource, bedrock:ListIngestionJobs, bedrock:GetIngestionJob, bedrock:StartIngestionJob | 対象KBのデータソース照合・同期開始・状態取得 |

モデル実行は、JP・GLOBALの推論プロファイルARNとNova基盤モデルのARNを許可しています。基盤モデル側にはbedrock:InferenceProfileArnの条件があります。S3一覧にはs3:prefix = documents/*、原本操作には対象バケット/documents/*の制限があります。IAM管理権限はこのロールに付与していません。

旧API用のRetrieveAndGenerate許可はResource: *とaws:RequestedRegion = ap-northeast-1の条件で残っています。現行の検索・生成はRetrieveとConverseです。本書作成時にポリシーの削除・変更は行っていません。

## 4. RAG原本を保存するS3バケット

### 4.1 原本の保存先

| 項目 | 現行設定 |
| --- | --- |
| バケット名 | omms-rag-poc-274501002328-apne1 |
| リージョン | 東京 ap-northeast-1 |
| 取り込み対象プレフィックス | documents/ |
| 原本URI | s3://omms-rag-poc-274501002328-apne1/documents/ |
| OMMSの保存方法 | documents/<UUID>/<元のファイル名>。同名原本も別キーに保存 |

再設定時はS3の汎用バケットを東京に作成し、documents/をRAGの取り込み対象にします。OMMSの資料管理設定と、KBのデータソース設定の両方で同じ保存先を指定します。原本ファイルはS3のオブジェクトとして保存し、会話DBへ保存するものではありません。

**画面写真 A07　S3原本の保存場所 documents/**

![A07 S3原本の保存場所 documents/](aws-bedrock-settings/screenshots/09-source-s3.jpg)

documents/配下を原本置き場として使う。UUIDフォルダーはOMMSが同名原本を上書きせずに保存するための構成である。　確認日：2026年12月29日。

[AWSコンソール](https://ap-northeast-1.console.aws.amazon.com/s3/buckets/omms-rag-poc-274501002328-apne1?region=ap-northeast-1&prefix=documents/)

パンくず：AWSコンソール → Amazon S3（東京） → 汎用バケット → omms-rag-poc-274501002328-apne1 → オブジェクト → documents/

### 4.2 公開範囲・暗号化・削除時の扱い

| 項目 | 現行設定 |
| --- | --- |
| パブリックアクセスをすべてブロック | オン。4つの個別ブロック設定もオン |
| オブジェクト所有者 | バケット所有者の強制。ACLは無効 |
| デフォルト暗号化 | SSE-S3（Amazon S3マネージドキー） |
| デフォルトストレージクラス | 標準 |
| バケットのバージョニング | 無効 |
| オブジェクトロック | 無効 |
| 静的ウェブサイトホスティング | 無効 |
| S3サーバーアクセスのログ記録 | 無効 |
| S3イベント通知 / EventBridge | イベント通知なし / オフ |

OMMSサーバーがIAM実行ロールでS3へアクセスするため、バケットを公開する必要はありません。バージョニングが無効なので、原本削除を通常のバージョン復元で取り消す構成ではありません。検索対象へ反映するには、追加・削除の後に別途KB同期が必要です。

SSE-S3とSSE-KMSは別です。画面に表示されるバケットキーの「有効」はKMS利用時の設定であり、このバケットの暗号化タイプがSSE-KMSであることを示しません。今回確認したデフォルト暗号化タイプはSSE-S3です。

**画面写真 A08　S3のパブリックアクセス遮断**

![A08 S3のパブリックアクセス遮断](aws-bedrock-settings/screenshots/11-s3-permissions.jpg)

パブリックアクセスをすべてブロックがオンであることを確認する。原本をインターネットへ公開する構成ではない。　確認日：2026年12月29日。

[AWSコンソール](https://ap-northeast-1.console.aws.amazon.com/s3/buckets/omms-rag-poc-274501002328-apne1?region=ap-northeast-1&prefix=documents/)

パンくず：AWSコンソール → Amazon S3（東京） → 汎用バケット → omms-rag-poc-274501002328-apne1 → アクセス許可 → ブロックパブリックアクセス（バケット設定）

**画面写真 A09　S3原本のデフォルト暗号化**

![A09 S3原本のデフォルト暗号化](aws-bedrock-settings/screenshots/15-s3-encryption.jpg)

暗号化タイプはSSE-S3。画面のバケットキー「有効」はKMSを使用する場合の設定であり、暗号化タイプがSSE-KMSという意味ではない。　確認日：2026年12月29日。

[AWSコンソール](https://ap-northeast-1.console.aws.amazon.com/s3/buckets/omms-rag-poc-274501002328-apne1?region=ap-northeast-1&prefix=documents/)

パンくず：AWSコンソール → Amazon S3（東京） → 汎用バケット → omms-rag-poc-274501002328-apne1 → プロパティ → デフォルトの暗号化

## 5. Bedrock Knowledge Baseと検索索引

### 5.1 Knowledge Baseの本体

| 項目 | 現行設定 |
| --- | --- |
| ナレッジベース名 | omms-rag-poc |
| ID | H8NYQHXGSO |
| ARN | arn:aws:bedrock:ap-northeast-1:274501002328:knowledge-base/H8NYQHXGSO |
| 状態 | 利用可能 |
| RAGタイプ | ベクトルストア |
| サービスロール | arn:aws:iam::274501002328:role/service-role/AmazonBedrockExecutionRoleForKnowledgeBase_OMMSPoC |
| ベクトルストア | Amazon S3 Vectors |
| 埋め込みモデル | Titan Text Embeddings v2（amazon.titan-embed-text-v2:0） |
| 埋め込みモデルARN | arn:aws:bedrock:ap-northeast-1::foundation-model/amazon.titan-embed-text-v2:0 |
| 埋め込み表現 / 次元 | 浮動小数点ベクトル / 1024次元 |

確認場所は東京リージョンのAmazon Bedrock → ナレッジベース → omms-rag-pocです。バージニア北部など別リージョンを開くと、このKBが一覧に出ない場合があります。IAMロールの画面が「グローバル」でも、KBやS3 Vectorsのリージョンがグローバルという意味ではありません。

再設定する場合はベクトルストアを使うKnowledge Baseを作成し、上記サービスロール、Titan Text Embeddings v2、1024次元のS3 Vectors索引を対応付けます。埋め込みモデルは検索用の数値表現を作るモデルで、回答文章を作るNovaの設定とは分けて管理します。

**画面写真 A10　Bedrock Knowledge Baseの概要**

![A10 Bedrock Knowledge Baseの概要](aws-bedrock-settings/screenshots/01-knowledge-base.jpg)

ナレッジベースomms-rag-poc、ID H8NYQHXGSO、サービスロールとS3データソースの対応を確認する。　確認日：2026年12月29日。

[AWSコンソール](https://ap-northeast-1.console.aws.amazon.com/bedrock-runtime/knowledge-bases/omms-rag-poc/H8NYQHXGSO)

パンくず：AWSコンソール → Amazon Bedrock（東京） → ナレッジベース → omms-rag-poc → ナレッジベース（KB）の概要

**画面写真 A12　検索用の埋め込みモデル**

![A12 検索用の埋め込みモデル](aws-bedrock-settings/screenshots/13-embedding-vector-store.jpg)

Titan Text Embeddings v2、浮動小数点ベクトル埋め込み、1024次元を確認する。Nova 2 Liteとは用途が異なる。　確認日：2026年12月29日。

[AWSコンソール](https://ap-northeast-1.console.aws.amazon.com/bedrock-runtime/knowledge-bases/omms-rag-poc/H8NYQHXGSO)

パンくず：AWSコンソール → Amazon Bedrock（東京） → ナレッジベース → omms-rag-poc → 埋め込みモデル

### 5.2 S3データソースと取り込み

参考：[ナレッジベースの元データの要件](https://docs.aws.amazon.com/bedrock/latest/userguide/knowledge-base-ds.html)

| 項目 | 現行設定 |
| --- | --- |
| データソース名 | omms-rag-documents |
| データソースID | CFX3UIJIFK |
| 種類 / 状態 | Amazon S3 / AVAILABLE |
| 接続先 | s3://omms-rag-poc-274501002328-apne1/documents/ |
| データの所在 | このAWSアカウント |
| 解析戦略 | デフォルト |
| チャンキング戦略 | デフォルト。分割サイズ・重複率を明示設定していない |
| APIでの取り込み追加設定 | vectorIngestionConfiguration = {} |
| 変換Lambda | 設定なし |
| データ削除ポリシー | DELETE |
| ソースファイル用の追加KMSキー | 指定なし。原本バケットはSSE-S3 |

再設定時はデータソースの種類にS3を選び、上記URIを入力します。デフォルトの解析・分割を使い、変換Lambdaは指定しません。今回のAPI取得結果では分割サイズや重複率が明示されていないため、特定の数値を設定済みとは記載していません。

DELETEはデータソースを削除したときに、ベクトルストア側の取り込みデータを削除する設定です。S3原本そのものを削除する操作とは別です。OMMSから原本を追加・削除しただけでは検索に反映されず、「検索に反映（同期）」で取り込みを実行します。

同期の確認では、ジョブの完了状態と「失敗」件数を併せて確認します。今回確認した最新ジョブRVKOVQDSFRは2026年12月27日21:39に完了、失敗件数0でした。これはその同期時点の結果であり、今後の資料の取り込み成功を保証するものではありません。

**画面写真 A11　S3データソースの接続先**

![A11 S3データソースの接続先](aws-bedrock-settings/screenshots/03-data-source-settings.jpg)

S3 URIが対象バケットのdocuments/であることを確認する。編集画面を閲覧しただけで、送信による変更は実行していない。　確認日：2026年12月29日。

[AWSコンソール](https://ap-northeast-1.console.aws.amazon.com/bedrock-runtime/knowledge-bases/omms-rag-poc/H8NYQHXGSO/omms-rag-documents/CFX3UIJIFK)

パンくず：AWSコンソール → Amazon Bedrock（東京） → ナレッジベース → omms-rag-poc → データソース → omms-rag-documents → 編集（データソースを編集）

### 5.3 S3 Vectorsのバケットと索引

| 項目 | 現行設定 |
| --- | --- |
| ベクトルバケット | bedrock-knowledge-base-xe9fz7 |
| インデックス名 | bedrock-knowledge-base-default-index |
| インデックスARN | arn:aws:s3vectors:ap-northeast-1:274501002328:bucket/bedrock-knowledge-base-xe9fz7/index/bedrock-knowledge-base-default-index |
| リージョン | 東京 ap-northeast-1 |
| ディメンション | 1024 |
| 距離メトリクス | ユークリッド（Euclidean） |
| 拡張インデックスモード | 有効 |
| 暗号化 | SSE-S3 |
| 全文検索メタデータ | 0件 |
| フィルタリング不可能なメタデータ | AMAZON_BEDROCK_TEXT<br>AMAZON_BEDROCK_METADATA |

原本の汎用S3バケットとは別の検索用バケットです。再設定時は埋め込みモデルの出力次元と索引の1024次元を一致させ、KBが本文・メタデータを扱うための2キーも対応付けます。現在の距離メトリクスはユークリッドであり、コサインと読み替えないでください。フィルタリング不可能なキーは作成後に変更できない旨がコンソールに表示されています。

**画面写真 A13　S3 Vectorsの索引とメタデータ**

![A13 S3 Vectorsの索引とメタデータ](aws-bedrock-settings/screenshots/17-vector-index.jpg)

![A13 S3 Vectorsの索引とメタデータ](aws-bedrock-settings/screenshots/18-vector-metadata.jpg)

索引は1024次元・ユークリッド距離。AMAZON_BEDROCK_TEXTとAMAZON_BEDROCK_METADATAはフィルタリング不可能なメタデータとして保持される。　確認日：2026年12月29日。

[AWSコンソール](https://ap-northeast-1.console.aws.amazon.com/s3/vectors/bucket/bedrock-knowledge-base-xe9fz7/index/bedrock-knowledge-base-default-index?region=ap-northeast-1)

パンくず：AWSコンソール → Amazon S3（東京） → ベクトルバケット → bedrock-knowledge-base-xe9fz7 → bedrock-knowledge-base-default-index → メタデータの設定

### 5.4 Bedrockが使用する専用サービスロール

| 項目 | 現行設定 |
| --- | --- |
| ロール名 | AmazonBedrockExecutionRoleForKnowledgeBase_OMMSPoC |
| ARN | arn:aws:iam::274501002328:role/service-role/AmazonBedrockExecutionRoleForKnowledgeBase_OMMSPoC |
| 信頼するサービス | bedrock.amazonaws.com |
| 信頼側アクション | sts:AssumeRole |
| 信頼条件 | aws:SourceAccount = 274501002328<br>aws:SourceArn = arn:aws:bedrock:ap-northeast-1:274501002328:knowledge-base/* |

| ポリシー | 主な許可と対象 |
| --- | --- |
| AmazonBedrockFoundationModelPolicyForKnowledgeBase_OMMSPoC | Titan Text Embeddings v2へのbedrock:InvokeModel。加えて、aws:CalledViaLast = bedrock.amazonaws.comを条件にMarketplaceのSubscribe / ViewSubscriptions / Unsubscribeが含まれる |
| AmazonBedrockS3PolicyForKnowledgeBase_OMMSPoC | 対象原本バケットのs3:ListBucket、documents/*のs3:GetObject。aws:ResourceAccount条件あり |
| AmazonBedrockS3VectorStorePolicyForKnowledgeBase_OMMSPoC | 対象インデックスのGetIndex / QueryVectors / PutVectors / GetVectors / DeleteVectors。aws:ResourceAccount条件あり |

MacのOMMSが引き受ける実行ロールとは別です。このサービスロールを引き受けるのはBedrockで、原本の読み取り、検索用の埋め込み生成、ベクトル索引の読み書きを担当します。再設定時は信頼先をbedrock.amazonaws.comとし、上記3ポリシーを付けます。各ポリシーの全文は同梱JSONに保存しています。

**画面写真 A14　Knowledge Base専用サービスロール**

![A14 Knowledge Base専用サービスロール](aws-bedrock-settings/screenshots/10-kb-role.jpg)

Bedrockが引き受けるサービスロールに、埋め込みモデル・S3読み取り・S3 Vectors操作の3ポリシーが付いていることを確認する。　確認日：2026年12月29日。

[AWSコンソール](https://us-east-1.console.aws.amazon.com/iam/home?region=us-east-1#/roles/details/AmazonBedrockExecutionRoleForKnowledgeBase_OMMSPoC?section=permissions)

パンくず：AWSコンソール → IAM（グローバル） → ロール → AmazonBedrockExecutionRoleForKnowledgeBase_OMMSPoC → 許可

## 6. AWS設定とOMMSの設定値の対応

次のJSONはAWSコンソールへ入力するものではなく、OMMSのappsettings.jsonに置く設定です。モデルID・KB ID・データソースID・保存先を、上のAWSリソースと一致させます。

```
{
  "Bedrock": {
    "Region": "ap-northeast-1",
    "ModelId": "jp.amazon.nova-2-lite-v1:0",
    "MaxOutputTokens": 800
  },
  "BedrockRag": {
    "KnowledgeBaseId": "H8NYQHXGSO",
    "ModelArn": "arn:aws:bedrock:ap-northeast-1:274501002328:inference-profile/global.amazon.nova-2-lite-v1:0",
    "NumberOfResults": 3,
    "MaxOutputTokens": 800,
    "HistoryExchanges": 6,
    "MaxHistoryCharacters": 6000,
    "MaxSourceCharacters": 2000,
    "MaxContextCharacters": 6000,
    "RewriteMaxOutputTokens": 256
  },
  "BedrockDocuments": {
    "DataSourceId": "CFX3UIJIFK",
    "BucketName": "omms-rag-poc-274501002328-apne1",
    "Prefix": "documents/"
  }
}
```

| 実装箇所 | 役割 |
| --- | --- |
| Program.cs | 東京リージョンのAWS SDKクライアントを登録。RAG用の検索・生成は自動再送なし |
| Services/BedrockChatService.cs | Bedrock:ModelIdでConverseを実行 |
| Services/BedrockRagService.cs | GLOBALで質問を書き直し、指定KBをRetrieveし、現在の資料抜粋をGLOBALのConverseへ渡す |
| Services/BedrockDocumentService.cs | GetDataSourceで保存先を照合し、S3原本管理と取り込みジョブを操作 |
| Properties/launchSettings.json | AWS_PROFILE=omms-anywhereを指定。過去のBearerトークンやアクセスキー環境変数を空にする |

履歴の直近6往復・6,000文字、検索結果最大3件・抜粋合計6,000文字、回答最大800トークン、会話履歴の3日保持はOMMS側の制御です。AWSナレッジベースに「最大往復数」や「OMMS履歴の保持日数」を設定する構成ではありません。

## 7. Macとの接続と確認コマンド

参考：[Roles Anywhere認証ヘルパー](https://docs.aws.amazon.com/rolesanywhere/latest/userguide/credential-helper.html)

MacのCLIプロファイルomms-anywhereは、credential_processからaws_signing_helperを呼び、AWS側の信頼アンカーARN・プロファイルARN・IAMロールARNと、Macの証明書を組み合わせます。SDKは必要に応じて一時認証情報を再取得します。AWS側の1時間のセッション時間と、Macの証明書自体の有効期限は別です。

| 項目 | 確認値・設定 |
| --- | --- |
| 実行用CLIプロファイル | omms-anywhere |
| リージョン | ap-northeast-1 |
| 証明書Subject | O=OMMS, CN=omms-mac-mini |
| 証明書Issuer | O=OMMS, CN=OMMS Local Root CA |
| 証明書の有効期限 | 2027年12月26日17:44:54 JST（公開証明書をopensslで確認） |
| 認証確認の結果 | assumed-role/OMMSRolesAnywhereRuntime/… |
| 管理用CLIプロファイル | omms-rag。設定管理用で、日常実行用とは別 |

次は読み取り専用の確認コマンドです。資料のアップロード、取り込み同期、モデルによる生成は実行しません。

```
aws sts get-caller-identity --profile omms-anywhere

aws bedrock-agent get-data-source \
  --knowledge-base-id H8NYQHXGSO \
  --data-source-id CFX3UIJIFK \
  --region ap-northeast-1 --profile omms-anywhere

aws bedrock get-inference-profile \
  --inference-profile-identifier global.amazon.nova-2-lite-v1:0 \
  --region ap-northeast-1 --profile omms-anywhere
```

今回、実行用のRoles Anywhere認証と上記読み取りAPIは成功しました。IAM・Roles Anywhere等の管理項目は、認証済みAWSコンソールから設定値を読み取りました。実行ロールの権限を広げて管理情報を取得する操作は行っていません。

## 8. 再設定時に照合する順序

対象アカウント274501002328を確認し、Bedrock・Roles Anywhere・S3 Vectorsは東京リージョンを選ぶ。IAMはグローバル画面で確認する。

原本S3バケットとdocuments/を用意し、非公開・SSE-S3等の設定を表と照合する。既存バケットを使う場合は新規作成しない。

Titan Text Embeddings v2と1024次元・ユークリッド距離のS3 Vectors索引、KB用サービスロールとデータソースを対応付ける。既存KBのIDが変わる場合はOMMS側も更新する。

Roles Anywhereの信頼アンカー、実行IAMロールの信頼関係・許可、Roles Anywhereプロファイルを対応付け、有効化状態と1時間のセッション時間を確認する。

Mac側で証明書とcredential_processを対応付け、omms-anywhereでSTSの引き受け先がOMMSRolesAnywhereRuntimeになることを確認する。

OMMSで通常チャットはJP、RAG生成はGLOBAL、検索先KB・資料管理データソース・S3 URIが本書の値と一致することを確認する。

資料を検索へ反映する場合だけ、意図した原本を追加して同期を実行し、完了状態と失敗件数を確認する。同期・埋め込み・生成にはそれぞれ料金が発生し得る。

現行構成は「通常チャットとRAGで共通の証明書認証を使い、回答モデルの処理範囲はJPとGLOBALで分け、RAGだけがS3原本・Knowledge Base・Titan・S3 Vectorsを使う」という対応です。環境を作り直す場合は、名前だけでなくARN・ID・プレフィックス・次元数まで一致を確認します。

## 9. 収録ファイルと出典

| ファイル | 内容 |
| --- | --- |
| aws-bedrock-settings.docx / .pdf | 全体構成図1枚、設定表、確認・再設定手順、画面写真15枚（14図版） |
| aws-bedrock-settings.md | リポジトリで差分確認できる本文と画面写真へのリンク |
| aws-bedrock-settings/diagrams/ | 全体構成図の画像と編集用SVG |
| aws-bedrock-settings/verified-settings.json | 本書作成時の確認値と確認方法 |
| aws-bedrock-settings/policies/runtime-*.json | OMMS実行ロールの現行信頼ポリシー・許可ポリシー |
| aws-bedrock-settings/policies/kb-*.json | KBサービスロールの現行信頼ポリシー・3つの許可ポリシー |
| aws-bedrock-settings/screenshots/ | 撮影したAWSコンソール画面。本文で使わない補足写真も含む |

現在値の主な出典は各写真のAWSコンソールです。GetDataSource・GLOBALのGetInferenceProfile・STSの結果を読み取りAPIで照合し、OMMSのappsettings.json、Program.cs、各サービスと対応付けました。新旧コンソールでラベルや配置が変わる場合があるため、URL・リソースID・設定値を併せて参照してください。

- [IAM Roles Anywhereの信頼モデル](https://docs.aws.amazon.com/rolesanywhere/latest/userguide/trust-model.html)

- [Roles Anywhere認証ヘルパー](https://docs.aws.amazon.com/rolesanywhere/latest/userguide/credential-helper.html)

- [クロスリージョン推論](https://docs.aws.amazon.com/bedrock/latest/userguide/cross-region-inference.html)

- [ナレッジベースの元データの要件](https://docs.aws.amazon.com/bedrock/latest/userguide/knowledge-base-ds.html)
