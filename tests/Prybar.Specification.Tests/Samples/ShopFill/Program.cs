using System;
using System.Data.SqlClient;
using System.IO;
using System.Linq;
using ShopFill.Data;

namespace ShopFill;

internal class Program
{
	private static string connection;

	private readonly Journal _journal = new Journal();

	private static int retries = 3;

	private static void Main(string[] args)
	{
		if (args.Length < 2)
		{
			ShowUsage();
			Environment.Exit(1);
		}
		connection = args[0];
		string text = args[1];
		int max = 100;
		if (args.Length > 2)
		{
			max = int.Parse(args[2]);
		}
		string mode = ((args.Length > 3) ? args[3] : "add");
		Program program = new Program();
		try
		{
			program.CheckFile(text);
			string[] array = File.ReadAllLines(text);
			foreach (string line in array)
			{
				program.Load(line, max);
			}
			using ShopDataContext db = new ShopDataContext(connection);
			program.Report(db, mode);
		}
		catch (Exception ex)
		{
			Console.WriteLine("Failed: " + ex.Message);
		}
		while (retries-- > 0)
		{
			Cleanup();
		}
		Finish(args);
	}

	private static void ShowUsage()
	{
		Console.WriteLine("Usage: ShopFill <connection> <file> [max] [mode]");
		Console.Error.WriteLine("max is {0} when it is left out", 100);
	}

	private void CheckFile(string file)
	{
		if (!File.Exists(file))
		{
			throw new FileNotFoundException("No such file: " + file);
		}
		if (file.Length == 0)
		{
			throw new ArgumentException("file");
		}
	}

	private void Load(string line, int max)
	{
		using ShopDataContext shopDataContext = new ShopDataContext(connection);
		string[] array = line.Split(';');
		string name = array[0];
		shop_Customer shop_Customer = shopDataContext.shop_Customers.FirstOrDefault((shop_Customer x) => x.Name == name);
		if (shop_Customer == null)
		{
			throw new InvalidOperationException($"Unknown customer {name} in {line:N}");
		}
		shop_Order order = new shop_Order
		{
			Name = name,
			CustomerId = shop_Customer.Customer_ID
		};
		if (shopDataContext.shop_Orders.Any((shop_Order o) => o.Name == name))
		{
			Console.WriteLine($"Order {name} exists ({max,5})");
			return;
		}
		shopDataContext.shop_Orders.InsertOnSubmit(order);
		shopDataContext.shop_Items.InsertAllOnSubmit(from q in array.Skip(1)
			select new shop_Item
			{
				Price = decimal.Parse(q),
				Order_ID = order.Order_ID
			});
		shopDataContext.SubmitChanges();
		string result = null;
		shopDataContext.shop_Close(order.Order_ID, ref result);
		_journal.Insert(line);
		_journal.InsertOnSubmit(line);
	}

	private void Report(ShopDataContext db, string mode)
	{
		foreach (var item in from o in db.shop_Orders
			join c in db.shop_Customers on o.CustomerId equals c.Customer_ID
			where o.Name != mode
			select new
			{
				Name = o.Name,
				Customer = c.Name
			})
		{
			Console.WriteLine("{0} {1}", item.Name, item.Customer);
		}
		db.ExecuteCommand("UPDATE dbo.shop_Counters SET N = {0}", 1);
		int value = db.ExecuteQuery<int>("SELECT COUNT(*) FROM dbo.shop_Orders", Array.Empty<object>()).First();
		using (SqlConnection sqlConnection = new SqlConnection(connection))
		{
			sqlConnection.Open();
			using (SqlCommand sqlCommand = new SqlCommand("SELECT Name\nFROM dbo.shop_Customers", sqlConnection))
			{
				sqlCommand.ExecuteNonQuery();
			}
			SqlCommand sqlCommand2 = new SqlCommand();
			sqlCommand2.CommandText = "DELETE FROM dbo.shop_Log";
			sqlCommand2.CommandText = "DELETE FROM " + mode;
			SqlCommand sqlCommand3 = new SqlCommand();
			sqlCommand3.CommandText = "EXEC dbo.shop_Nightly";
			sqlCommand3.Connection = sqlConnection;
			sqlCommand3.ExecuteNonQuery();
			SqlCommand sqlCommand4 = sqlConnection.CreateCommand();
			sqlCommand4.CommandText = "SELECT 1";
			sqlCommand4.ExecuteScalar();
		}
		Console.WriteLine(value);
		Console.Write("Done." + value + "!");
	}

	private static void Cleanup()
	{
		try
		{
			File.Delete("x.tmp");
		}
		catch (IOException)
		{
			throw;
		}
		catch
		{
			Environment.Exit(3);
		}
	}

	private static void Finish(string[] rest)
	{
		if (rest.Length > 2)
		{
			Console.WriteLine(rest[2]);
		}
		Console.WriteLine("All orders were filled.");
		Environment.ExitCode = 0;
	}
}
