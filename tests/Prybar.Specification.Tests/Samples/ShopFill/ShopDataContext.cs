using System;
using System.Data.Linq;
using System.Data.Linq.Mapping;
using System.Reflection;

namespace ShopFill.Data;

[Database(Name = "Shop")]
public class ShopDataContext : DataContext
{
	private static MappingSource mappingSource = new AttributeMappingSource();

	public Table<shop_Order> shop_Orders => GetTable<shop_Order>();

	public Table<shop_Customer> shop_Customers => GetTable<shop_Customer>();

	public Table<shop_Item> shop_Items => GetTable<shop_Item>();

	public Table<shop_Audit> shop_Audits => GetTable<shop_Audit>();

	public ShopDataContext(string connection)
		: base(connection, mappingSource)
	{
	}

	[Function(Name = "dbo.shop_Close")]
	public int shop_Close([Parameter(Name = "Order_ID", DbType = "Int")] int? order_ID, [Parameter(Name = "Result", DbType = "NVarChar(20)")] ref string result)
	{
		IExecuteResult executeResult = ExecuteMethodCall(this, (MethodInfo)MethodBase.GetCurrentMethod(), order_ID, result);
		result = (string)executeResult.GetParameterValue(1);
		return (int)executeResult.ReturnValue;
	}

	[Function(Name = "dbo.shop_Purge")]
	public ISingleResult<shop_Item> shop_Purge([Parameter(DbType = "DateTime")] DateTime? before)
	{
		return (ISingleResult<shop_Item>)ExecuteMethodCall(this, (MethodInfo)MethodBase.GetCurrentMethod(), before).ReturnValue;
	}
}
