using System.Data.Linq;
using System.Data.Linq.Mapping;

namespace ShopFill.Data;

[Table(Name = "dbo.shop_Items")]
public class shop_Item
{
	private int _Item_ID;

	private int _Order_ID;

	private EntityRef<shop_Order> _shop_Order;

	private decimal _Price;

	[Column(Storage = "_Item_ID", DbType = "Int NOT NULL", IsPrimaryKey = true)]
	public int Item_ID
	{
		get
		{
			return _Item_ID;
		}
		set
		{
			_Item_ID = value;
		}
	}

	[Column(Storage = "_Order_ID", DbType = "Int NOT NULL")]
	public int Order_ID
	{
		get
		{
			return _Order_ID;
		}
		set
		{
			_Order_ID = value;
		}
	}

	[Column(Storage = "_Price")]
	public decimal Price
	{
		get
		{
			return _Price;
		}
		set
		{
			_Price = value;
		}
	}

	[Association(Name = "shop_Order_shop_Item", Storage = "_shop_Order", ThisKey = "Order_ID", OtherKey = "Order_ID", IsForeignKey = true)]
	public shop_Order shop_Order
	{
		get
		{
			return _shop_Order.Entity;
		}
		set
		{
			_shop_Order.Entity = value;
		}
	}
}
