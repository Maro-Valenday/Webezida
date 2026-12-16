using Microsoft.Data.Sqlite;

namespace Webezida.Services;

/// <summary>
/// The one writable, configurable place where mutable runtime state lives.
///
/// Before this existed the SQLite file, its -wal/-shm siblings, the schema-reconcile
/// <c>*.bak</c> snapshots and a stray curl <c>cookies.txt</c> all sat in the SOURCE TREE. That is
/// wrong for a deployed app: the image/app directory is rebuilt on every deploy, is often
/// read-only under a non-root user, and a database in a source tree is a database that gets
/// overwritten by the next <c>dotnet publish</c>.
///
/// Everything is now addressed through <see cref="DataDirectory"/>:
/// <list type="bullet">
///   <item>the SQLite file,</item>
///   <item>its -wal/-shm siblings (SQLite creates them beside it),</item>
///   <item>the <c>*.bak</c> snapshots (<c>DbInitializer.BackupAsync</c> already derives the
///         directory from the resolved database path, so they follow automatically),</item>
///   <item>the DataProtection key ring (<c>&lt;data&gt;/keys</c>).</item>
/// </list>
///
/// Configured by <c>Storage:DataDirectory</c> (environment variable
/// <c>Storage__DataDirectory</c>). A relative value is resolved against the content root, so the
/// same setting means "<c>&lt;app&gt;/data</c>" locally and "/var/lib/webezida" in the container.
/// The directory is created on demand, on every start.
/// </summary>
public sealed class AppStorage
{
    public AppStorage(string dataDirectory) => DataDirectory = dataDirectory;

    /// <summary>Absolute path of the writable data directory. Guaranteed to exist.</summary>
    public string DataDirectory { get; }

    /// <summary>Absolute path of the SQLite database inside <see cref="DataDirectory"/>.</summary>
    public string DatabasePath =>
        Path.Combine(DataDirectory, Webezida.Services.DataDirectory.DefaultDatabaseFileName);

    /// <summary>
    /// Directory holding the DataProtection key ring. It lives beside the database so that the same
    /// volume persists BOTH the content and the admin cookie keys: without this the key ring is
    /// regenerated on every container start and every operator is logged out.
    /// </summary>
    public string KeysDirectory => Path.Combine(DataDirectory, "keys");
}

/// <summary>
/// Resolves and creates the data directory, and points the SQLite connection string at it.
/// </summary>
public static class DataDirectory
{
    /// <summary>Default value of <c>Storage:DataDirectory</c>: <c>data-dir</c> under the content root.
///
/// The name is deliberately NOT "data": the project already has a SOURCE folder <c>Data/</c>
/// holding <c>AppDbContext.cs</c>, and on a case-insensitive filesystem (Windows, macOS) "data"
/// resolves to it. That would drop the SQLite file in among the C# sources, and a <c>data/</c>
/// line in .dockerignore or .gitignore would quietly exclude AppDbContext.cs itself - the build
/// would break, or the DbContext would vanish from the repository.</summary>
    public const string DefaultName = "data-dir";

    public const string DefaultDatabaseFileName = "webezida.db";

    /// <summary>
    /// Absolute path of the data directory, created if missing.
    ///
    /// Order of precedence: <c>Storage__DataDirectory</c> env var, then
    /// <c>Storage:DataDirectory</c> in appsettings/env, then <c>&lt;content root&gt;/data</c>.
    /// </summary>
    public static string Resolve(IConfiguration cfg, string contentRoot)
    {
        var configured = (cfg["Storage:DataDirectory"] ?? "").Trim();
        if (configured.Length == 0) configured = DefaultName;

        var full = Path.IsPathRooted(configured)
            ? Path.GetFullPath(configured)
            : Path.GetFullPath(Path.Combine(contentRoot, configured));

        Directory.CreateDirectory(full);
        return full;
    }

    /// <summary>
    /// Rewrites <c>ConnectionStrings:Default</c> so the database file lives inside
    /// <paramref name="dataDirectory"/>.
    ///
    /// An ABSOLUTE data source is left alone on purpose: an operator who sets
    /// <c>ConnectionStrings__Default=Data Source=/mnt/big/webezida.db</c> meant it, and silently
    /// relocating it would be worse than honouring it. A RELATIVE one (the shipped default,
    /// <c>Data Source=webezida.db</c>, which used to resolve against the current working directory
    /// and therefore against the source tree) is resolved into the data directory.
    ///
    /// In-memory and URI data sources (":memory:", "file::memory:") are passed through untouched.
    /// </summary>
    public static string ResolveSqliteConnectionString(string? connectionString, string dataDirectory)
    {
        var configured = (connectionString ?? "").Trim();
        if (configured.Length == 0)
            return new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(dataDirectory, DefaultDatabaseFileName),
            }.ToString();

        SqliteConnectionStringBuilder parsed;
        try { parsed = new SqliteConnectionStringBuilder(configured); }
        catch (ArgumentException) { return configured; } // not a SQLite string; hands off untouched

        var source = (parsed.DataSource ?? "").Trim();
        if (source.Length == 0)
            parsed.DataSource = Path.Combine(dataDirectory, DefaultDatabaseFileName);
        else if (!Path.IsPathRooted(source) && !source.Contains(':'))
            parsed.DataSource = Path.Combine(dataDirectory, source);

        return parsed.ToString();
    }
}
