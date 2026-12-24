using System.ComponentModel;
using System.Data.Linq;
using System.Data.Linq.Mapping;

namespace ShopFill.Data;

[Table(Name = "dbo.shop_Orders")]
public class shop_Order : INotifyPropertyChanging, INotifyPropertyChanged
{
	private static PropertyChangingEventArgs emptyChangingEventArgs = new PropertyChangingEventArgs(string.Empty);

	private int _Order_ID;

	private string _Name;

	private int? _Customer_ID;

	private Binary _Version;

	private EntityRef<shop_Customer> _shop_Customer;

	private EntitySet<shop_Item> _shop_Items;

	[Column(Storage = "_Order_ID", AutoSync = AutoSync.OnInsert, DbType = "Int NOT NULL IDENTITY", IsPrimaryKey = true, IsDbGenerated = true)]
	public int Order_ID
	{
		get
		{
			return _Order_ID;
		}
		set
		{
			if (_Order_ID != value)
			{
				SendPropertyChanging();
				_Order_ID = value;
				SendPropertyChanged("Order_ID");
			}
		}
	}

	[Column(Storage = "_Name", DbType = "NVarChar(50)")]
	public string Name
	{
		get
		{
			return _Name;
		}
		set
		{
			if (_Name != value)
			{
				SendPropertyChanging();
				_Name = value;
				SendPropertyChanged("Name");
			}
		}
	}

	[Column(Name = "Customer_ID", Storage = "_Customer_ID", DbType = "Int")]
	public int? CustomerId
	{
		get
		{
			return _Customer_ID;
		}
		set
		{
			if (_Customer_ID != value)
			{
				if (_shop_Customer.HasLoadedOrAssignedValue)
				{
					throw new ForeignKeyReferenceAlreadyHasValueException();
				}
				_Customer_ID = value;
			}
		}
	}

	[Association(Name = "shop_Order_shop_Item", Storage = "_shop_Items", ThisKey = "Order_ID", OtherKey = "Order_ID")]
	public EntitySet<shop_Item> shop_Items
	{
		get
		{
			return _shop_Items;
		}
		set
		{
			_shop_Items.Assign(value);
		}
	}

	[Association(Name = "shop_Customer_shop_Order", Storage = "_shop_Customer", ThisKey = "CustomerId", OtherKey = "Customer_ID", IsForeignKey = true)]
	public shop_Customer shop_Customer
	{
		get
		{
			return _shop_Customer.Entity;
		}
		set
		{
			_shop_Customer.Entity = value;
		}
	}

	public event PropertyChangingEventHandler PropertyChanging;

	public event PropertyChangedEventHandler PropertyChanged;

	public shop_Order()
	{
		_shop_Items = new EntitySet<shop_Item>(attach_shop_Items, detach_shop_Items);
		_shop_Customer = default(EntityRef<shop_Customer>);
	}

	protected virtual void SendPropertyChanging()
	{
		if (this.PropertyChanging != null)
		{
			this.PropertyChanging(this, emptyChangingEventArgs);
		}
	}

	protected virtual void SendPropertyChanged(string propertyName)
	{
		if (this.PropertyChanged != null)
		{
			this.PropertyChanged(this, new PropertyChangedEventArgs(propertyName));
		}
	}

	private void attach_shop_Items(shop_Item entity)
	{
		SendPropertyChanging();
		entity.shop_Order = this;
	}

	private void detach_shop_Items(shop_Item entity)
	{
		SendPropertyChanging();
		entity.shop_Order = null;
	}
}
