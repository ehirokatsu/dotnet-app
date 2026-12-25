using Amazon;
using Amazon.BedrockRuntime;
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
builder.Services.AddTransient<BedrockRagService>();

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
app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();
