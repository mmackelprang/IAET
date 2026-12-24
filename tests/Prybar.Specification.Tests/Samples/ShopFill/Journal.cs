using System.Collections.Generic;

namespace ShopFill;

internal class Journal
{
	private readonly List<string> _lines = new List<string>();

	public void Insert(string line)
	{
		_lines.Add(line);
	}

	public void InsertOnSubmit(string line)
	{
		_lines.Add(line);
	}
}
