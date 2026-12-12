namespace OMMS.Models;

/// <summary>ユーザ管理画面とDBアクセスで受け渡すユーザ情報。</summary>
public class UserBean
{
    /// <summary>DBで採番されたユーザのID。</summary>
    public int Id { get; set; }
    /// <summary>ユーザ管理で使う利用者ID。DB採番のIdとは区別する。</summary>
    public string UserId { get; set; } = string.Empty;
    /// <summary>ユーザの氏名。</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>ユーザのメールアドレス。</summary>
    public string Email { get; set; } = string.Empty;
}
