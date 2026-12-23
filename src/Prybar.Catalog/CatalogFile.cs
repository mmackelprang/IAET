using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Prybar.Catalog;

/// <summary>Checks and opens a catalog database by its path.</summary>
public static class CatalogFile
{
    /// <summary>The connection string for a path, which can hold any character.</summary>
    public static string ConnectionString(string path) => new SqliteConnectionStringBuilder { DataSource = path }.ToString();

    /// <summary>
    /// Says why a file cannot be used as a catalog, or null when it can. Opens it for reading only, so a file that is
    /// empty, belongs to something else, or has another version stays as it is.
    /// </summary>
    public static string? FindProblem(string path)
    {
        var connection = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString();
        try
        {
            using var context = new CatalogDbContext(new DbContextOptionsBuilder<CatalogDbContext>().UseSqlite(connection).Options);
            // Reads every column that the views need, so an older version of the tables is found too.
            _ = context.Sessions.AsNoTracking().OrderBy(e => e.Id).FirstOrDefault();
            _ = context.Requests.AsNoTracking().OrderBy(e => e.Id).FirstOrDefault();
            _ = context.EndpointGroups.AsNoTracking().OrderBy(e => e.Id).FirstOrDefault();
            _ = context.Streams.AsNoTracking().OrderBy(e => e.Id).FirstOrDefault();
            return null;
        }
        catch (SqliteException ex)
        {
            return ex.Message;
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or InvalidCastException)
        {
            return ex.Message;
        }
    }
}
