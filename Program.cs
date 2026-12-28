using Amazon;
using Amazon.BedrockRuntime;
using Amazon.BedrockAgent;
using Amazon.S3;
using Amazon.BedrockAgentRuntime;
using OMMS.Components;
using OMMS.Db.dao;
using OMMS.Services;

// Webアプリの設定・DI・ログを構成する起点を作成する。
// builder：設定・サービス登録・Webホストを構築するビルダー。
var builder = WebApplication.CreateBuilder(args);

// 1. DIコンテナへのサービス登録
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

// ProductDao の登録
// DBアクセスは都度生成し、会話履歴の時刻には共通のTimeProviderを使う。
builder.Services.AddTransient<ProductDao>();
builder.Services.AddTransient<UserDao>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddTransient<GeminiConversationDao>();
builder.Services.AddTransient<BedrockConversationDao>();
builder.Services.AddTransient<BedrockRagConversationDao>();
// Gemini向けサービスには管理されたHttpClientを注入する。
builder.Services.AddHttpClient<AIService>();
builder.Services.AddHttpClient<GeminiChatService>();
builder.Services.AddHttpClient<GeminiRagService>();
// 通常チャット用のAWSクライアントは共通化し、設定されたリージョンを使う。
builder.Services.AddSingleton<IAmazonBedrockRuntime>(serviceProvider =>
{
    // configuration：DIコンテナから取得するアプリケーション設定。
    var configuration = serviceProvider.GetRequiredService<IConfiguration>();
    // regionName：Bedrockへ接続するAWSリージョン名。未設定時は東京リージョン。
    var regionName = configuration["Bedrock:Region"] ?? "ap-northeast-1";
    return new AmazonBedrockRuntimeClient(RegionEndpoint.GetBySystemName(regionName));
});
builder.Services.AddTransient<BedrockChatService>();
// RAG用クライアントは呼び出し時に作り、認証取得エラーもサービス内で処理する。
builder.Services.AddSingleton<Func<IAmazonBedrockAgentRuntime>>(serviceProvider => () =>
{
    // configuration：DIコンテナから取得するアプリケーション設定。
    var configuration = serviceProvider.GetRequiredService<IConfiguration>();
    return new AmazonBedrockAgentRuntimeClient(new AmazonBedrockAgentRuntimeConfig
    {
        RegionEndpoint = RegionEndpoint.GetBySystemName(configuration["Bedrock:Region"] ?? "ap-northeast-1"),
        // RAGの自動再送を無効にして、意図しない追加リクエストを避ける。
        MaxErrorRetry = 0,
        Timeout = TimeSpan.FromSeconds(60)
    });
});
// RAGの質問書き直し・回答生成にも、自動再送しない専用のConverseクライアントを使う。
builder.Services.AddSingleton<Func<IAmazonBedrockRuntime>>(serviceProvider => () =>
{
    var configuration = serviceProvider.GetRequiredService<IConfiguration>();
    return new AmazonBedrockRuntimeClient(new AmazonBedrockRuntimeConfig
    {
        RegionEndpoint = RegionEndpoint.GetBySystemName(configuration["Bedrock:Region"] ?? "ap-northeast-1"),
        MaxErrorRetry = 0,
        Timeout = TimeSpan.FromSeconds(60)
    });
});
builder.Services.AddTransient<BedrockRagService>();
// 全画面で共有し、同じ会話への同時送信を履歴の読み取り前に止める。
builder.Services.AddSingleton<BedrockRagConversationGate>();

// 原本管理は同じ実行プロファイルを使い、AWSクライアントは操作時に生成する。
// S3：原本の一覧・保存・取得・削除を担当する。認証はSDKのプロファイル設定から取得する。
builder.Services.AddSingleton<Func<IAmazonS3>>(sp => () => new AmazonS3Client(new AmazonS3Config
{
    RegionEndpoint = RegionEndpoint.GetBySystemName(sp.GetRequiredService<IConfiguration>()["Bedrock:Region"] ?? "ap-northeast-1"),
    MaxErrorRetry = 0, Timeout = TimeSpan.FromSeconds(60)
}));
// BedrockAgent：データソースの確認と取り込みジョブの開始・状態取得を担当する。
builder.Services.AddSingleton<Func<IAmazonBedrockAgent>>(sp => () => new AmazonBedrockAgentClient(new AmazonBedrockAgentConfig
{
    RegionEndpoint = RegionEndpoint.GetBySystemName(sp.GetRequiredService<IConfiguration>()["Bedrock:Region"] ?? "ap-northeast-1"),
    MaxErrorRetry = 0, Timeout = TimeSpan.FromSeconds(60)
}));
// 同じ変更記録DAOをインターフェースでも共有し、資料管理サービスの操作ロックもサーバー内で共有する。
builder.Services.AddSingleton<BedrockDocumentStateDao>();
builder.Services.AddSingleton<IBedrockDocumentChangeStore>(sp => sp.GetRequiredService<BedrockDocumentStateDao>());
builder.Services.AddSingleton<BedrockDocumentService>();



// app：設定とサービス登録を反映して構築したWebアプリ。
var app = builder.Build();

// 起動時に必要なテーブルを用意し、保持期限を過ぎた会話を削除する。
// scope：起動時のDB初期化で使うサービスの生存期間を区切るスコープ。
using (var scope = app.Services.CreateScope())
{
    // userDao：ユーザテーブルの初期化を実行するDBアクセスサービス。
    var userDao = scope.ServiceProvider.GetRequiredService<UserDao>();
    await userDao.EnsureTableAsync();
    // geminiConversationDao：会話履歴のテーブル作成と期限切れ削除を行うサービス。
    var geminiConversationDao = scope.ServiceProvider.GetRequiredService<GeminiConversationDao>();
    await geminiConversationDao.EnsureTablesAsync();
    await geminiConversationDao.DeleteExpiredAsync();
    var bedrockConversationDao = scope.ServiceProvider.GetRequiredService<BedrockConversationDao>();
    await bedrockConversationDao.EnsureTablesAsync();
    await bedrockConversationDao.DeleteExpiredAsync();
    var ragConversationDao = scope.ServiceProvider.GetRequiredService<BedrockRagConversationDao>();
    await ragConversationDao.EnsureTablesAsync();
    await ragConversationDao.DeleteExpiredAsync();
    // 原本を変更した事実を再起動後も保持できるよう、変更時刻の保存テーブルを用意する。
    await scope.ServiceProvider.GetRequiredService<BedrockDocumentStateDao>().EnsureTableAsync();
}

// 2. HTTPリクエストパイプラインの設定
// 開発環境以外では詳細例外の代わりにエラー画面を使い、HSTSを有効にする。
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}

// エラーステータスの表示先を設定し、HTTPSと偽造リクエスト対策を組み込む。
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseHttpsRedirection();
app.UseAntiforgery();

// 静的ファイルとサーバー対話型のRazorコンポーネントを公開する。
// 原本取得用ルートを公開する。S3のキー・ETagの検証は資料管理サービスで行う。
app.MapBedrockDocumentEndpoints();
app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();
