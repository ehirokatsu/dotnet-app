namespace OMMS.Models;

/// <summary>商品管理画面とDBアクセスで受け渡す商品情報。</summary>
public class ProductBean
{
    /// <summary>DBで採番された商品のID。</summary>
    public int Id { get; set; }
    /// <summary>商品の管理コード。</summary>
    public string Code { get; set; } = string.Empty;
    /// <summary>画面に表示する商品名。</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>商品の価格。</summary>
    public decimal Price { get; set; }
}