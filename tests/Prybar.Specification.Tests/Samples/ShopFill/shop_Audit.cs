using System.Data.Linq.Mapping;

namespace ShopFill.Data;

[Table(Name = "dbo.shop_Audit")]
public class shop_Audit
{
	[Column(DbType = "NVarChar(200)")]
	public string Text;

	[Column(IsPrimaryKey = true, DbType = "Int NOT NULL")]
	public int Audit_ID { get; set; }
}
