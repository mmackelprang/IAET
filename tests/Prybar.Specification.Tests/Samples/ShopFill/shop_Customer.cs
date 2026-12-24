using System.Data.Linq.Mapping;

namespace ShopFill.Data;

[Table(Name = "dbo.shop_Customers")]
public class shop_Customer
{
	private int _Customer_ID;

	private string _Name;

	[Column(Storage = "_Customer_ID", DbType = "Int NOT NULL", IsPrimaryKey = true)]
	public int Customer_ID
	{
		get
		{
			return _Customer_ID;
		}
		set
		{
			_Customer_ID = value;
		}
	}

	[Column(Storage = "_Name", DbType = "NVarChar(80) NOT NULL", CanBeNull = false)]
	public string Name
	{
		get
		{
			return _Name;
		}
		set
		{
			_Name = value;
		}
	}
}
