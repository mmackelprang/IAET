using System.Net;
using System.Text.Json;
using FluentAssertions;
using Prybar.Tests.Probes;

namespace Prybar.Export.Tests;

/// <summary>Passwords in the forms of SQL, and those that code puts together from texts.</summary>
public sealed class SqlRedactionTests
{
    private readonly TrafficRedactor _redactor = new();

    [Theory]
    // T-SQL marks a text in Unicode with an N.
    [InlineData("CREATE LOGIN shop WITH PASSWORD = N'fakeSecret01Zq'", "CREATE LOGIN shop WITH PASSWORD = N'[REDACTED]'")]
    [InlineData("ALTER LOGIN shop WITH PASSWORD=N'fakeSecret01Zq', CHECK_POLICY = OFF", "ALTER LOGIN shop WITH PASSWORD=N'[REDACTED]', CHECK_POLICY = OFF")]
    [InlineData("CREATE LOGIN shop WITH PASSWORD = N'fakeSecret''01Zq fakeSecret' MUST_CHANGE", "CREATE LOGIN shop WITH PASSWORD = N'[REDACTED]' MUST_CHANGE")]
    [InlineData("CREATE LOGIN shop WITH PASSWORD = 'fakeSecret''01Zq fakeSecret' MUST_CHANGE", "CREATE LOGIN shop WITH PASSWORD = '[REDACTED]' MUST_CHANGE")]
    [InlineData("UPDATE Users SET [Password] = N'fakeSecret01Zq' WHERE Id = 1", "UPDATE Users SET [Password] = N'[REDACTED]' WHERE Id = 1")]
    [InlineData("SELECT 1 FROM Users WHERE [Pwd]='fakeSecret01Zq' AND [Name] = N'Miller'", "SELECT 1 FROM Users WHERE [Pwd]='[REDACTED]' AND [Name] = N'Miller'")]
    // Oracle and MySQL
    [InlineData("CREATE USER shop IDENTIFIED BY 'fakeSecret01Zq'", "CREATE USER shop IDENTIFIED BY '[REDACTED]'")]
    [InlineData("create user shop identified by \"fakeSecret01Zq\" default tablespace x", "create user shop identified by \"[REDACTED]\" default tablespace x")]
    [InlineData("CREATE USER shop IDENTIFIED BY fakeSecret01Zq", "CREATE USER shop IDENTIFIED BY [REDACTED]")]
    [InlineData("ALTER USER 'a'@'%' IDENTIFIED WITH mysql_native_password BY 'fakeSecret01Zq'", "ALTER USER 'a'@'%' IDENTIFIED WITH mysql_native_password BY '[REDACTED]'")]
    [InlineData("GRANT ALL ON *.* TO 'a'@'%' IDENTIFIED BY PASSWORD '*fakeSecret01Zq'", "GRANT ALL ON *.* TO 'a'@'%' IDENTIFIED BY PASSWORD '[REDACTED]'")]
    // Procedures of SQL Server
    [InlineData("EXEC sp_addlogin 'shop', 'fakeSecret01Zq'", "EXEC sp_addlogin 'shop', '[REDACTED]'")]
    [InlineData("exec master..sp_addlogin N'shop', N'fakeSecret01Zq', N'Orders'", "exec master..sp_addlogin N'shop', N'[REDACTED]', N'Orders'")]
    [InlineData("EXEC sp_addlogin @loginame = 'shop', @passwd = N'fakeSecret01Zq'", "EXEC sp_addlogin @loginame = 'shop', @passwd = N'[REDACTED]'")]
    [InlineData("EXEC sp_password 'fakeSecret01Zq', 'fakeSecret02Zq', 'shop'", "EXEC sp_password '[REDACTED]', '[REDACTED]', 'shop'")]
    [InlineData("EXEC sp_addlinkedsrvlogin 'SRV', 'false', NULL, 'shop', 'fakeSecret01Zq'", "EXEC sp_addlinkedsrvlogin 'SRV', 'false', NULL, 'shop', '[REDACTED]'")]
    // Rows
    [InlineData("INSERT INTO dbo.Users (Name, [Password], Age) VALUES (N'Miller', N'fakeSecret01Zq', 5)", "INSERT INTO dbo.Users (Name, [Password], Age) VALUES (N'Miller', N'[REDACTED]', 5)")]
    [InlineData("insert into `users`(`name`,`pwd`)\nvalues ('a, (b)', 'fakeSecret01Zq'), ('c''d', 'fakeSecret02Zq')", "insert into `users`(`name`,`pwd`)\nvalues ('a, (b)', '[REDACTED]'), ('c''d', '[REDACTED]')")]
    [InlineData("INSERT Users (Day, Password) VALUES (CONVERT(varchar(8), GETDATE(), 112), 'fakeSecret01Zq')", "INSERT Users (Day, Password) VALUES (CONVERT(varchar(8), GETDATE(), 112), '[REDACTED]')")]
    // Variables, and a value in brackets
    [InlineData("DECLARE @pwd nvarchar(50) = N'fakeSecret01Zq', @name sysname = N'Miller'", "DECLARE @pwd nvarchar(50) = N'[REDACTED]', @name sysname = N'Miller'")]
    [InlineData("declare @Password as varchar(max)='fakeSecret01Zq'", "declare @Password as varchar(max)='[REDACTED]'")]
    [InlineData("CREATE LOGIN shop WITH PASSWORD=(N'fakeSecret01Zq')", "CREATE LOGIN shop WITH PASSWORD=(N'[REDACTED]')")]
    [InlineData("UPDATE t SET [Password] = ( 'fakeSecret01Zq' ), [Name] = ('Miller')", "UPDATE t SET [Password] = ( '[REDACTED]' ), [Name] = ('Miller')")]
    // PostgreSQL and MySQL
    [InlineData("ALTER USER a PASSWORD 'fakeSecret01Zq'", "ALTER USER a PASSWORD '[REDACTED]'")]
    [InlineData("create role shop with login encrypted password 'fakeSecret01Zq' valid until 'infinity'", "create role shop with login encrypted password '[REDACTED]' valid until 'infinity'")]
    [InlineData("UPDATE mysql.user SET Host = 'shop', x = PASSWORD('fakeSecret01Zq')", "UPDATE mysql.user SET Host = 'shop', x = PASSWORD('[REDACTED]')")]
    // Lists, another server, and rows that are returned
    [InlineData("SELECT 1 FROM Users WHERE Password IN ('fakeSecret01Zq', N'fakeSecret02Zq') AND Name IN ('Miller')", "SELECT 1 FROM Users WHERE Password IN ('[REDACTED]', N'[REDACTED]') AND Name IN ('Miller')")]
    [InlineData("SELECT 1 FROM Users WHERE (u.[Pwd] NOT IN ('fakeSecret01Zq'))", "SELECT 1 FROM Users WHERE (u.[Pwd] NOT IN ('[REDACTED]'))")]
    [InlineData("SELECT * FROM OPENROWSET('SQLNCLI', 'shop';'reader';'fakeSecret01Zq', 'SELECT 1')", "SELECT * FROM OPENROWSET('SQLNCLI', 'shop';'reader';'[REDACTED]', 'SELECT 1')")]
    [InlineData("INSERT INTO Users (Name, Password) OUTPUT inserted.Id VALUES ('Miller', 'fakeSecret01Zq')", "INSERT INTO Users (Name, Password) OUTPUT inserted.Id VALUES ('Miller', '[REDACTED]')")]
    [InlineData("INSERT INTO Users (Name, Password) OUTPUT inserted.Id INTO @ids (Id) VALUES ('Miller', 'fakeSecret01Zq')", "INSERT INTO Users (Name, Password) OUTPUT inserted.Id INTO @ids (Id) VALUES ('Miller', '[REDACTED]')")]
    public void A_password_in_SQL_is_hidden_and_nothing_else(string sql, string expected)
    {
        ArgumentNullException.ThrowIfNull(sql);
        ArgumentNullException.ThrowIfNull(expected);
        _redactor.RedactFound("string", sql).Should().Be(expected);
        _redactor.RedactFound("source", $"run(@\"{sql.Replace("\"", "\"\"", StringComparison.Ordinal)}\");").Should().Be($"run(@\"{expected.Replace("\"", "\"\"", StringComparison.Ordinal)}\");");
        // In settings, the signs of XML are written as entities.
        var settings = _redactor.RedactFound("settings", $"<c><add key=\"Setup\" value=\"{WebUtility.HtmlEncode(sql)}\" /></c>");
        settings.Should().NotContain("fakeSecret").And.NotContain("01Zq").And.Contain("[REDACTED]");
        _redactor.RedactFound("settings", JsonSerializer.Serialize(new { Setup = sql })).Should().NotContain("fakeSecret").And.NotContain("01Zq");
    }

    /// <summary>Python and JavaScript write a backslash before a quote.</summary>
    [Theory]
    [InlineData("password = 'fakeSecret\\'01Zq fakeSecret'; name = 'a'", "password = '[REDACTED]'; name = 'a'")]
    [InlineData("SET @sql = 'CREATE LOGIN a WITH PASSWORD = ''fakeSecret''''01Zq'', CHECK_POLICY = OFF'", "SET @sql = 'CREATE LOGIN a WITH PASSWORD = ''[REDACTED]'', CHECK_POLICY = OFF'")]
    public void A_quote_inside_a_password_does_not_end_it(string text, string expected) =>
        _redactor.RedactFound("string", text).Should().Be(expected);

    /// <summary>A line of a settings file that is quoted as it is.</summary>
    [Theory]
    [InlineData("&#39;")]
    [InlineData("&apos;")]
    [InlineData("&quot;")]
    [InlineData("&#x27;")]
    public void A_password_between_entities_is_hidden(string quote) =>
        _redactor.RedactFound("string", $"<add value=\"ALTER LOGIN a WITH PASSWORD = N{quote}fakeSecret and more{quote}, CHECK_POLICY = OFF\" />")
            .Should().Be($"<add value=\"ALTER LOGIN a WITH PASSWORD = N{quote}[REDACTED]{quote}, CHECK_POLICY = OFF\" />");

    [Theory]
    [InlineData("password = \"fakeSecret\" + \"01Zq\";")]
    [InlineData("string password = \"fakeSecret\"\n    + \"01Zq\" + \"fakeSecret\";")]
    [InlineData("const string Password = \"fake\" + Secret + \"fakeSecret01Zq\";")]
    [InlineData("login.Password = (\"fakeSecret\" + \"01Zq\");")]
    [InlineData("Login(user, password: \"fakeSecret\" + \"01Zq\");")]
    [InlineData("new NetworkCredential(\"shop\", \"fakeSecret\" + \"01Zq\");")]
    [InlineData("SetPassword(\"fakeSecret\" + \"01Zq\");")]
    [InlineData("values.Add(\"password\", \"fakeSecret\" + \"01Zq\");")]
    public void Each_part_of_a_password_in_code_is_hidden(string code) =>
        _redactor.RedactFound("source", code).Should().NotContain("fakeSecret").And.NotContain("01Zq").And.Contain("\"[REDACTED]\"");

    [Fact]
    public void Each_part_of_a_password_in_a_text_is_hidden() =>
        _redactor.RedactFound("string", "password = 'fakeSecret' + '01Zq' + 'x'; name = 'a' + 'b'").Should().Be("password = '[REDACTED]' + '[REDACTED]' + '[REDACTED]'; name = 'a' + 'b'");

    [Theory]
    [InlineData("Each order is identified by 'number' and \"year\".")]
    [InlineData("The customer is identified by name.")]
    [InlineData("INSERT INTO shop_Orders (Name, Price) VALUES ('Miller', 5)")]
    [InlineData("INSERT INTO Users (Name, Password) VALUES (@name, @password)")]
    [InlineData("INSERT INTO Users (Name, Password) VALUES ('{0}', '{1}')")]
    [InlineData("INSERT INTO Users (Name, Password) VALUES (?, NULL)")]
    [InlineData("INSERT INTO Users (Name, Password) SELECT Name, '' FROM Old")]
    [InlineData("Insert the card (password) values (1) are shown.")]
    [InlineData("UPDATE t SET [Name] = N'Miller', [Order] = 'x'")]
    [InlineData("sp_addlogin failed, please try again.")]
    [InlineData("EXEC sp_addlogin @name, @password")]
    [InlineData("CREATE USER shop FOR LOGIN shop")]
    [InlineData("SELECT N'a' + N'b' AS [Text]")]
    [InlineData("Enter your password, 'Miller'.")]
    [InlineData("The password 'Miller' is wrong.")]
    [InlineData("Create user failed. The password 'Miller' is wrong.")]
    [InlineData("DECLARE @name nvarchar(50) = N'Miller', @password nvarchar(50) = N''")]
    [InlineData("ALTER USER a PASSWORD NULL")]
    [InlineData("ALTER USER shop WITH NAME = b")]
    [InlineData("SELECT 1 FROM t WHERE Kind IN ('password', 'token') AND Id IN (1, 2)")]
    [InlineData("SELECT 1 FROM t WHERE Password IN (SELECT Name FROM Old WHERE Kind = 'x')")]
    [InlineData("SELECT 1 FROM t WHERE Password IN (@a, @b)")]
    [InlineData("SELECT * FROM OPENROWSET('SQLNCLI', 'Server=shop;Trusted_Connection=yes;', 'SELECT 1')")]
    [InlineData("SELECT * FROM OPENROWSET(BULK 'orders.txt', SINGLE_CLOB) AS x")]
    [InlineData("Write the password in ('Settings').")]
    public void Ordinary_text_stays(string text)
    {
        _redactor.RedactFound("string", text).Should().Be(text);
        _redactor.RedactFound("note", text).Should().Be(text);
        var code = $"Show({JsonSerializer.Serialize(text, Plain)});";
        _redactor.RedactFound("source", code).Should().Be(code);
    }

    [Theory]
    [InlineData("var text = \"Password\" + \": \" + name;")]
    [InlineData("var line = \"The password \" + \"is wrong.\";")]
    [InlineData("if (kind == \"password\" + suffix) Show(\"Miller\" + \"5\");")]
    [InlineData("values.Add(\"name\", \"Mil\" + \"ler\");")]
    [InlineData("Show(\"password\", \"Enter your \" + \"password again.\");")]
    public void Ordinary_code_stays(string code) => _redactor.RedactFound("source", code).Should().Be(code);

    [Theory]
    [InlineData("INSERT INTO a (", "password, ", "")]
    [InlineData("INSERT INTO a (password) VALUES ", "('x', ", "")]
    [InlineData("", "INSERT INTO a (b", "")]
    [InlineData("", "INSERT a(password) VALUES (", "")]
    [InlineData("", "IDENTIFIED BY ", "")]
    [InlineData("", "create user a ", "")]
    [InlineData("", "sp_addlogin ", "")]
    [InlineData("sp_addlogin ", "'a''", "")]
    [InlineData("", "[Password] = N'", "")]
    [InlineData("password = 'a'", " + 'a'", "")]
    [InlineData("", "password = 'a' + ", "")]
    [InlineData("password = N'", "''", "")]
    [InlineData("password = N&#39;", "&#39", "")]
    [InlineData("", "DECLARE @pwd nvarchar(", "")]
    [InlineData("", "@pwd ", "")]
    [InlineData("", "alter user a ", "")]
    [InlineData("alter user a", " password", "")]
    [InlineData("", "and password in (", "")]
    [InlineData("and ", "a.", "")]
    [InlineData("and password in (", "'x', ", "")]
    [InlineData("", "password = (", "")]
    [InlineData("", "PASSWORD(", "")]
    [InlineData("", "OPENROWSET('a', ", "")]
    [InlineData("OPENROWSET(", "'a';", "")]
    [InlineData("", "INSERT INTO a (password) OUTPUT a ", "")]
    public void Long_texts_take_linear_time(string start, string part, string end)
    {
        foreach (var kind in new[] { "string", "source", "settings" })
            LinearTime.Check(count => start + string.Concat(Enumerable.Repeat(part, count)) + end, 5_000, text => _redactor.RedactFound(kind, text));
    }

    private static readonly JsonSerializerOptions Plain = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
}
