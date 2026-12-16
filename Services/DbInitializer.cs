using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Webezida.Data;

namespace Webezida.Services;

/// <summary>
/// Upgrades the existing SQLite database in place: EnsureCreated cannot ALTER
/// tables or add new ones on an existing DB, so missing columns/tables are
/// applied here with plain SQL. One shared DB only (TASK.md section 11).
/// </summary>
public static class DbInitializer
{
    private static readonly (string Table, string Column, string Ddl)[] Columns =
    [
        ("NewsItems", "GeneratedSummary", "TEXT"),
        ("NewsItems", "GeneratedLanguage", "VARCHAR(16)"),
        ("NewsItems", "OriginalImageUrl", "VARCHAR(2048)"),
        ("NewsItems", "LocalImagePath", "VARCHAR(512)"),
        ("NewsItems", "ImageSource", "VARCHAR(32)"),
        ("NewsItems", "ImageStatus", "VARCHAR(32)"),
        ("NewsItems", "ImageWidth", "INTEGER NOT NULL DEFAULT 0"),
        ("NewsItems", "ImageHeight", "INTEGER NOT NULL DEFAULT 0"),
        ("NewsItems", "SelectedImagePath", "VARCHAR(512)"),
        ("GeneratedPosts", "Summary", "TEXT NOT NULL DEFAULT ''"),
        ("GeneratedPosts", "Language", "VARCHAR(16) NOT NULL DEFAULT ''"),
        ("GeneratedPosts", "ImagePromptJson", "TEXT NOT NULL DEFAULT '{}'"),
        // reference provenance (TASK.md section 22) + fact-check report (section 15).
        // Only columns the EF model still declares. The meme-era image columns were removed from the
        // model, and an ADD COLUMN for a column the model does not have is worse than useless: the
        // reconcile pass would drop it again on the very same start, mutating the schema twice and
        // writing a fresh backup on every boot.
        ("NewsImages", "SourcePageUrl", "VARCHAR(2048) NOT NULL DEFAULT ''"),
        ("NewsImages", "Author", "VARCHAR(160) NOT NULL DEFAULT ''"),
        ("NewsImages", "License", "VARCHAR(128) NOT NULL DEFAULT ''"),
        ("NewsItems", "FactCheckJson", "TEXT NOT NULL DEFAULT ''"),
        ("NewsItems", "FactCheckAt", "TEXT"),
        // title options (TASK.md sections 3/16) + post quality gate (sections 17-18)
        ("NewsItems", "TitleVariantsJson", "TEXT NOT NULL DEFAULT '[]'"),
        ("NewsItems", "SelectedTitleIndex", "INTEGER NOT NULL DEFAULT 0"),
        ("NewsItems", "QualityStatus", "VARCHAR(16) NOT NULL DEFAULT ''"),
        ("NewsItems", "QualityScore", "INTEGER NOT NULL DEFAULT 0"),
        ("NewsItems", "QualityJson", "TEXT NOT NULL DEFAULT ''"),
        ("GeneratedPosts", "TitleVariantsJson", "TEXT NOT NULL DEFAULT '[]'"),
        // translation quality gate diagnostics (TASK.md v7 sections 13-14)
        ("NewsItems", "TitleLanguageScore", "REAL NOT NULL DEFAULT 0"),
        ("NewsItems", "LeadLanguageScore", "REAL NOT NULL DEFAULT 0"),
        ("NewsItems", "BodyLanguageScore", "REAL NOT NULL DEFAULT 0"),
        ("NewsItems", "MixedLanguage", "INTEGER NOT NULL DEFAULT 0"),
        ("NewsItems", "TranslationGateResult", "VARCHAR(16) NOT NULL DEFAULT ''"),
        ("NewsItems", "TranslationGateReason", "VARCHAR(512) NOT NULL DEFAULT ''"),
        // content-type axis + status provenance (Track W1). Ordinal 0 IS NewsContentType.News, so the
        // DEFAULT 0 backfills every existing row and every existing source with the documented
        // default instead of a sentinel the model would have to special-case.
        ("NewsItems", "ContentType", "INTEGER NOT NULL DEFAULT 0"),
        ("NewsItems", "DomainProfileId", "VARCHAR(64) NOT NULL DEFAULT ''"),
        // Deterministic categorization diagnostics. These are separate from GeneratedPost
        // confidence: they describe the rule matches that selected the source category.
        ("NewsItems", "CategoryReason", "VARCHAR(512) NOT NULL DEFAULT ''"),
        ("NewsItems", "CategoryScore", "INTEGER NOT NULL DEFAULT 0"),
        ("NewsItems", "CategoryConfidence", "REAL NOT NULL DEFAULT 0"),
        ("NewsItems", "StatusActor", "VARCHAR(16) NOT NULL DEFAULT ''"),
        ("NewsItems", "StatusReason", "VARCHAR(512) NOT NULL DEFAULT ''"),
        ("Sources", "ContentType", "INTEGER NOT NULL DEFAULT 0"),
        ("Sources", "DomainProfileId", "VARCHAR(64) NOT NULL DEFAULT ''"),
        // End-of-article credit line (public feed). The reconcile pass below DROPS every physical
        // column the EF model does not declare, so this entry and NewsItem.AttributionText must land
        // together: adding only the model property would create nothing on an existing database, and
        // adding only the DDL would have the column dropped again on the very same start. NOT NULL
        // with an empty default is deliberate - an existing row has no credit yet, and the read path
        // composes the identical sentence on the fly until the next generation writes it.
        ("NewsItems", "AttributionText", "VARCHAR(512) NOT NULL DEFAULT ''"),
        // Provenance of NewsItems.PublishedAt. Same schema rule as AttributionText above: the EF
        // property and this DDL must land together or the reconcile pass drops the column again.
        // NOT NULL with an empty default is deliberate - a row collected before this change has no
        // provenance to record, and "" correctly means "this engine did not learn a source date",
        // which is exactly what every pre-existing row's NULL PublishedAt already said.
        ("NewsItems", "PublishedAtSource", "VARCHAR(32) NOT NULL DEFAULT ''"),
        // Tags the SOURCE PAGE carried (public feed ?tags= filter). Same schema rule as above: this
        // DDL entry and NewsItem.SourceTags must land together, because the reconcile pass drops a
        // physical column the EF model does not declare. Separate from NewsItem.Tags because that
        // column is overwritten by the generation step with the model's keyword tags — see the
        // property remarks.
        ("NewsItems", "SourceTags", "VARCHAR(512) NOT NULL DEFAULT ''"),
        // Section 16 length-retry trace (JOB 0). Same schema rule as the two entries above: this DDL
        // entry and NewsItem.GenerationTrace must land together, because the reconcile pass drops
        // every physical column the EF model does not declare. NOT NULL with an empty default, so an
        // existing row reads as "the retry was not attempted" instead of NULL.
        ("NewsItems", "GenerationTrace", "VARCHAR(512) NOT NULL DEFAULT ''"),
    ];

    /// <summary>Safety net for a database that has no NewsImages table at all. The shape is kept in
    /// sync with the EF model on purpose: this statement is only reached when the model-driven
    /// EnsureCreated did not create the table, and a column here that the model does not declare
    /// would be added and then dropped again by the reconcile pass on the same start.</summary>
    private const string NewsImagesDdl = """
        CREATE TABLE IF NOT EXISTS "NewsImages" (
            "Id" INTEGER NOT NULL CONSTRAINT "PK_NewsImages" PRIMARY KEY AUTOINCREMENT,
            "NewsItemId" INTEGER NOT NULL,
            "Kind" TEXT NOT NULL,
            "LocalPath" TEXT NOT NULL,
            "SourceUrl" TEXT NOT NULL,
            "SourcePageUrl" TEXT NOT NULL,
            "Author" TEXT NOT NULL,
            "License" TEXT NOT NULL,
            "Width" INTEGER NOT NULL,
            "Height" INTEGER NOT NULL,
            "Status" TEXT NOT NULL,
            "Error" TEXT NULL,
            "CreatedAt" TEXT NOT NULL,
            CONSTRAINT "FK_NewsImages_NewsItems_NewsItemId" FOREIGN KEY ("NewsItemId")
                REFERENCES "NewsItems" ("Id") ON DELETE CASCADE
        )
        """;

    /// <summary>Indexes over columns added above. Rebuilt on every start (drop + create), which is
    /// cheap at this size and guarantees an index never outlives the column it was built on.</summary>
    private static readonly (string Table, string Index, string Ddl)[] Indexes =
    [
        ("NewsImages", "IX_NewsImages_NewsItemId",
            "CREATE INDEX IF NOT EXISTS \"IX_NewsImages_NewsItemId\" ON \"NewsImages\" (\"NewsItemId\")"),
        ("NewsItems", "IX_NewsItems_QualityStatus",
            "CREATE INDEX IF NOT EXISTS \"IX_NewsItems_QualityStatus\" ON \"NewsItems\" (\"QualityStatus\")"),
        ("NewsItems", "IX_NewsItems_ContentType",
            "CREATE INDEX IF NOT EXISTS \"IX_NewsItems_ContentType\" ON \"NewsItems\" (\"ContentType\")"),
        ("Sources", "IX_Sources_Enabled_Language_ContentType",
            "CREATE INDEX IF NOT EXISTS \"IX_Sources_Enabled_Language_ContentType\" ON \"Sources\" (\"Enabled\", \"Language\", \"ContentType\")"),
        // Retry rows are keyed by the normalized feed/item URL.  The legacy database only had a
        // non-unique index, so the reconcile pass below collapses any historical races before this
        // unique index is rebuilt.
        ("IngestAttempts", "IX_IngestAttempts_NormalizedUrl",
            "CREATE UNIQUE INDEX IF NOT EXISTS \"IX_IngestAttempts_NormalizedUrl\" ON \"IngestAttempts\" (\"NormalizedUrl\")"),
    ];

    public static async Task EnsureUpgradedAsync(IServiceProvider sp)
    {
        using var scope = sp.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var log = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("DbInitializer");
        await db.Database.EnsureCreatedAsync();
        var conn = db.Database.GetDbConnection();
        await conn.OpenAsync();
        try
        {
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = NewsImagesDdl;
                await cmd.ExecuteNonQueryAsync();
            }
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    CREATE TABLE IF NOT EXISTS "IngestAttempts" (
                        "Id" INTEGER NOT NULL CONSTRAINT "PK_IngestAttempts" PRIMARY KEY AUTOINCREMENT,
                        "SourceName" VARCHAR(160) NOT NULL DEFAULT '',
                        "SourceUrl" VARCHAR(2048) NOT NULL DEFAULT '',
                        "NormalizedUrl" VARCHAR(2048) NOT NULL DEFAULT '',
                        "AttemptCount" INTEGER NOT NULL DEFAULT 0,
                        "LastError" VARCHAR(1024),
                        "NextRetryAt" TEXT,
                        "Status" VARCHAR(32) NOT NULL DEFAULT 'deferred',
                        "CreatedAt" TEXT NOT NULL,
                        "UpdatedAt" TEXT NOT NULL
                    )
                    """;
                await cmd.ExecuteNonQueryAsync();
            }
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "CREATE INDEX IF NOT EXISTS \"IX_IngestAttempts_NormalizedUrl\" ON \"IngestAttempts\" (\"NormalizedUrl\")";
                await cmd.ExecuteNonQueryAsync();
            }
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    CREATE TABLE IF NOT EXISTS "AppSettings" (
                        "Id" INTEGER NOT NULL CONSTRAINT "PK_AppSettings" PRIMARY KEY AUTOINCREMENT,
                        "Key" VARCHAR(64) NOT NULL,
                        "Value" VARCHAR(512) NOT NULL DEFAULT '',
                        "UpdatedAt" TEXT NOT NULL
                    )
                    """;
                await cmd.ExecuteNonQueryAsync();
            }
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "CREATE UNIQUE INDEX IF NOT EXISTS \"IX_AppSettings_Key\" ON \"AppSettings\" (\"Key\")";
                await cmd.ExecuteNonQueryAsync();
            }
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    CREATE TABLE IF NOT EXISTS "CollectorLeases" (
                        "LeaseKey" VARCHAR(64) NOT NULL CONSTRAINT "PK_CollectorLeases" PRIMARY KEY,
                        "OwnerId" VARCHAR(64) NOT NULL,
                        "LeaseUntilUtc" TEXT NOT NULL,
                        "Version" INTEGER NOT NULL DEFAULT 0
                    )
                    """;
                await cmd.ExecuteNonQueryAsync();
                cmd.CommandText = "CREATE INDEX IF NOT EXISTS \"IX_CollectorLeases_LeaseUntilUtc\" ON \"CollectorLeases\" (\"LeaseUntilUtc\")";
                await cmd.ExecuteNonQueryAsync();
            }
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    CREATE TABLE IF NOT EXISTS "TelegramPublications" (
                        "Id" INTEGER NOT NULL CONSTRAINT "PK_TelegramPublications" PRIMARY KEY AUTOINCREMENT,
                        "NewsItemId" INTEGER NOT NULL,
                        "IdempotencyKey" VARCHAR(96) NOT NULL DEFAULT '',
                        "Mode" VARCHAR(16) NOT NULL DEFAULT 'test',
                        "Status" VARCHAR(16) NOT NULL DEFAULT 'pending',
                        "AttemptCount" INTEGER NOT NULL DEFAULT 0,
                        "NextAttemptAt" TEXT NULL,
                        "ClaimedUntilUtc" TEXT NULL,
                        "ClaimOwner" VARCHAR(96) NULL,
                        "ProviderMessageId" VARCHAR(128) NULL,
                        "LastError" VARCHAR(1024) NULL,
                        "PayloadHash" VARCHAR(64) NULL,
                        "CreatedAt" TEXT NOT NULL,
                        "UpdatedAt" TEXT NOT NULL,
                        "SentAt" TEXT NULL,
                        CONSTRAINT "FK_TelegramPublications_NewsItems_NewsItemId"
                            FOREIGN KEY ("NewsItemId") REFERENCES "NewsItems" ("Id") ON DELETE CASCADE
                    )
                    """;
                await cmd.ExecuteNonQueryAsync();
                cmd.CommandText = "CREATE UNIQUE INDEX IF NOT EXISTS \"IX_TelegramPublications_NewsItemId\" ON \"TelegramPublications\" (\"NewsItemId\")";
                await cmd.ExecuteNonQueryAsync();
                cmd.CommandText = "CREATE INDEX IF NOT EXISTS \"IX_TelegramPublications_Status_NextAttemptAt\" ON \"TelegramPublications\" (\"Status\", \"NextAttemptAt\")";
                await cmd.ExecuteNonQueryAsync();
            }
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    CREATE TABLE IF NOT EXISTS "InferenceTasks" (
                        "Id" INTEGER NOT NULL CONSTRAINT "PK_InferenceTasks" PRIMARY KEY AUTOINCREMENT,
                        "IdempotencyKey" VARCHAR(160) NOT NULL,
                        "Operation" VARCHAR(64) NOT NULL,
                        "NewsItemId" INTEGER NULL,
                        "Status" VARCHAR(16) NOT NULL DEFAULT 'pending',
                        "AttemptCount" INTEGER NOT NULL DEFAULT 0,
                        "NextAttemptAt" TEXT NULL,
                        "LeaseUntilUtc" TEXT NULL,
                        "ClaimOwner" VARCHAR(96) NULL,
                        "LastError" VARCHAR(1024) NULL,
                        "ResultText" TEXT NULL,
                        "ResultModel" VARCHAR(128) NULL,
                        "ResultStructured" INTEGER NOT NULL DEFAULT 0,
                        "CreatedAt" TEXT NOT NULL,
                        "UpdatedAt" TEXT NOT NULL,
                        "StartedAt" TEXT NULL,
                        "CompletedAt" TEXT NULL,
                        "CancelledAt" TEXT NULL
                    )
                    """;
                await cmd.ExecuteNonQueryAsync();
                cmd.CommandText = "CREATE UNIQUE INDEX IF NOT EXISTS \"IX_InferenceTasks_IdempotencyKey\" ON \"InferenceTasks\" (\"IdempotencyKey\")";
                await cmd.ExecuteNonQueryAsync();
                cmd.CommandText = "CREATE INDEX IF NOT EXISTS \"IX_InferenceTasks_Status_NextAttemptAt\" ON \"InferenceTasks\" (\"Status\", \"NextAttemptAt\")";
                await cmd.ExecuteNonQueryAsync();
            }
            foreach (var (table, column, ddl) in Columns)
            {
                var exists = false;
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = $"PRAGMA table_info(\"{table}\")";
                    using var r = await cmd.ExecuteReaderAsync();
                    while (await r.ReadAsync())
                        if (string.Equals(r.GetString(1), column, StringComparison.OrdinalIgnoreCase)) { exists = true; break; }
                }
                if (!exists)
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = $"ALTER TABLE \"{table}\" ADD COLUMN \"{column}\" {ddl}";
                    await cmd.ExecuteNonQueryAsync();
                    log.LogInformation("DB upgraded: {Table}.{Column} added", table, column);
                }
            }
            // Schema reconciliation BEFORE indexes: a column that the EF model no longer maps must
            // be gone before anything is written. Meme fields (TASK.md sections 11-14) were deleted
            // from the C# model but stayed in the physical file as NOT NULL without a default, so
            // every INSERT failed with "NOT NULL constraint failed: NewsItems.MemeType" and the whole
            // ingestion pipeline was dead. The EF model is the single source of truth.
            await ReconcileObsoleteSchemaAsync(db, conn, log);
            // Then the one invariant a column reconcile cannot express: an article may be linked to a
            // source only once. Runs before the index loop so the UNIQUE index is in place for writes.
            await NormalizeLinkedSourcesAsync(conn, log);
            // Retry state has the same identity property. A process-level gate prevents races inside
            // one host, but a second host can still create two rows before either one commits. Collapse
            // those legacy rows before replacing the old non-unique index.
            await NormalizeIngestAttemptsAsync(conn, log);
            // Indexes come AFTER the columns: creating an index before its column exists is
            // impossible, and an index that outlives a column it was built on makes every write to
            // the table fail with "database disk image is malformed". A stale index is therefore
            // dropped and rebuilt instead of being reused.
            foreach (var (table, index, ddl) in Indexes)
            {
                // The retry index is repaired atomically by NormalizeIngestAttemptsAsync. Do not
                // drop a valid unique index here: doing so would reopen a write window for a second
                // process during startup.
                if (index == "IX_IngestAttempts_NormalizedUrl"
                    && await IsUniqueIndexAsync(conn, "IngestAttempts", index))
                {
                    log.LogInformation("Index already unique: {Index}", index);
                    continue;
                }
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"DROP INDEX IF EXISTS \"{index}\"; {ddl}";
                await cmd.ExecuteNonQueryAsync();
                log.LogInformation("Index rebuilt: {Index}", index);
            }
        }
        finally { await conn.CloseAsync(); }
    }

    // ---------------------------------------------------------------------------------------
    // Model-driven schema reconciliation
    //
    // EnsureCreated() and the ADD COLUMN list above only ever move the physical schema FORWARD.
    // When a column is removed from the C# model (meme workflow, TASK.md sections 11-14) the old
    // column stays in the SQLite file. If it is NOT NULL without a default, EF stops sending it in
    // INSERTs and SQLite rejects every row - the pipeline dies at the write while fetching works
    // fine. That is exactly what happened to webezida.db, so obsolete columns are dropped here and
    // the EF model stays the only source of truth.
    // ---------------------------------------------------------------------------------------

    private static async Task ReconcileObsoleteSchemaAsync(AppDbContext db, DbConnection conn, ILogger log)
    {
        var modelTables = new Dictionary<string, ITable>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in db.Model.GetRelationalModel().Tables)
            if (t.Schema is null) modelTables[t.Name] = t;

        var dbTables = await ReadPhysicalTablesAsync(conn);

        var obsolete = new List<(string Table, string Column)>();
        var orphans = new List<string>();
        foreach (var (table, columns) in dbTables)
        {
            if (!modelTables.TryGetValue(table, out var mt)) { orphans.Add(table); continue; }
            var mapped = new HashSet<string>(mt.Columns.Select(c => c.Name), StringComparer.OrdinalIgnoreCase);
            foreach (var c in columns)
                if (!mapped.Contains(c) && !c.Equals("rowid", StringComparison.OrdinalIgnoreCase))
                    obsolete.Add((table, c));
        }

        if (obsolete.Count == 0 && orphans.Count == 0)
        {
            log.LogInformation("Schema reconciled: physical schema matches the EF model ({T} tables)", modelTables.Count);
            return;
        }

        await BackupAsync(conn, log);

        var rebuilt = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (table, column) in obsolete)
        {
            if (rebuilt.Contains(table)) continue; // rebuild already produced the model shape
            try
            {
                await ExecAsync(conn, $"ALTER TABLE \"{table}\" DROP COLUMN \"{column}\"");
                log.LogInformation("Schema reconciled: obsolete column {Table}.{Column} dropped", table, column);
            }
            catch (DbException ex)
            {
                // SQLite refuses DROP COLUMN when the column is indexed or referenced; rebuild instead.
                log.LogWarning(ex, "DROP COLUMN {Table}.{Column} refused, rebuilding table {Table}",
                    table, column, table);
                await RebuildTableAsync(db, conn, table, modelTables[table], dbTables[table], log);
                rebuilt.Add(table);
            }
        }

        foreach (var table in orphans)
        {
            long rows = 0;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = $"SELECT COUNT(*) FROM \"{table}\"";
                rows = Convert.ToInt64(await cmd.ExecuteScalarAsync());
            }
            if (rows == 0)
            {
                await ExecAsync(conn, $"DROP TABLE \"{table}\"");
                log.LogInformation("Schema reconciled: orphan table {Table} (not in the EF model, empty) dropped", table);
            }
            else
            {
                log.LogWarning("Schema reconciled: orphan table {Table} kept - {Rows} rows, not in the EF model",
                    table, rows);
            }
        }
    }

    private static async Task<Dictionary<string, List<string>>> ReadPhysicalTablesAsync(DbConnection conn)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var names = new List<string>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name";
            using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) names.Add(r.GetString(0));
        }
        foreach (var name in names)
        {
            var columns = new List<string>();
            using (var cmd = conn.CreateCommand())
            {
                // interpolated from sqlite_master, never from user input
                cmd.CommandText = $"PRAGMA table_info(\"{name.Replace("\"", "\"\"", StringComparison.Ordinal)}\")";
                using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync()) columns.Add(r.GetString(1));
            }
            result[name] = columns;
        }
        return result;
    }

    /// <summary>Consistent snapshot via VACUUM INTO - safe while the connection is open, unlike a file copy.</summary>
    private static async Task BackupAsync(DbConnection conn, ILogger log, string reason = "pre-reconcile")
    {
        var file = conn.DataSource;
        if (string.IsNullOrWhiteSpace(file) || !File.Exists(file)) return;
        try
        {
            var full = Path.GetFullPath(file);
            var bak = Path.Combine(Path.GetDirectoryName(full) ?? ".",
                $"{Path.GetFileNameWithoutExtension(full)}.{DateTime.UtcNow:yyyyMMdd-HHmmss}.{reason}.bak");
            await ExecAsync(conn, $"VACUUM INTO '{bak.Replace("'", "''", StringComparison.Ordinal)}'");
            log.LogInformation("Schema reconcile: consistent backup written to {Path}", bak);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Schema reconcile: backup failed, destructive reconcile is being skipped");
            throw;
        }
    }

    /// <summary>
    /// Enforces the one-link-per-(item, source URL) invariant that the EF model declares as a unique
    /// index. NewsPipeline.LinkSource used to be a no-op guard over an unloaded navigation, so the
    /// dedup and canonical-cluster paths attached the very same source URL twice; two single-column
    /// indexes existed and none of them was UNIQUE, so the database happily stored the twins. Existing
    /// duplicates are collapsed (oldest row wins, it carries the original fetch time) and the legacy
    /// single-column indexes are replaced by the unique composite one.
    /// </summary>
    private static async Task NormalizeLinkedSourcesAsync(DbConnection conn, ILogger log)
    {
        const string unique = "IX_NewsItemSources_NewsItemId_SourceUrl";
        long duplicates;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT COALESCE(SUM(c - 1), 0) FROM (
                    SELECT COUNT(*) AS c FROM "NewsItemSources"
                    GROUP BY "NewsItemId", "SourceUrl" HAVING COUNT(*) > 1)
                """;
            duplicates = Convert.ToInt64(await cmd.ExecuteScalarAsync() ?? 0L);
        }
        var legacy = new[] { "IX_NewsItemSources_NewsItemId", "IX_NewsItemSources_SourceUrl" };
        if (duplicates == 0 && await IndexExistsAsync(conn, unique)) return;

        await BackupAsync(conn, log, "pre-link-dedupe");
        if (duplicates > 0)
        {
            await ExecAsync(conn, """
                DELETE FROM "NewsItemSources"
                WHERE "Id" NOT IN (SELECT MIN("Id") FROM "NewsItemSources" GROUP BY "NewsItemId", "SourceUrl")
                """);
            log.LogWarning("Linked sources: removed {Count} duplicate row(s) (same news item + same source URL)", duplicates);
        }
        foreach (var name in legacy)
            await ExecAsync(conn, $"DROP INDEX IF EXISTS \"{name}\"");
        await ExecAsync(conn,
            $"CREATE UNIQUE INDEX IF NOT EXISTS \"{unique}\" ON \"NewsItemSources\" (\"NewsItemId\", \"SourceUrl\")");
        log.LogInformation("Linked sources: unique index {Index} in place", unique);
    }

    /// <summary>
    /// Enforces one retry ledger row per normalized URL. Existing deployments used a plain index,
    /// which allowed concurrent processes to create competing counters and backoff windows. Keep the
    /// row with the greatest attempt count, then the freshest update, so a dedupe never rolls a retry
    /// budget backwards. The unique index itself is rebuilt by <see cref="Indexes"/> after this pass.
    /// </summary>
    private static async Task NormalizeIngestAttemptsAsync(DbConnection conn, ILogger log)
    {
        const string unique = "IX_IngestAttempts_NormalizedUrl";
        long duplicates;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT COALESCE(SUM(c - 1), 0) FROM (
                    SELECT COUNT(*) AS c FROM "IngestAttempts"
                    GROUP BY "NormalizedUrl" HAVING COUNT(*) > 1)
                """;
            duplicates = Convert.ToInt64(await cmd.ExecuteScalarAsync() ?? 0L);
        }

        if (duplicates == 0 && await IsUniqueIndexAsync(conn, "IngestAttempts", unique))
            return;

        await BackupAsync(conn, log, "pre-ingest-attempt-dedupe");
        await ExecAsync(conn, "BEGIN IMMEDIATE");
        try
        {
            // Recheck and collapse while the write lock is held. Another process may have inserted a
            // retry row after the first observation but before this transaction began.
            await ExecAsync(conn, """
                DELETE FROM "IngestAttempts"
                WHERE "Id" NOT IN (
                    SELECT keep."Id"
                    FROM "IngestAttempts" AS keep
                    WHERE keep."Id" = (
                        SELECT candidate."Id"
                        FROM "IngestAttempts" AS candidate
                        WHERE candidate."NormalizedUrl" = keep."NormalizedUrl"
                        ORDER BY candidate."AttemptCount" DESC,
                                 candidate."UpdatedAt" DESC,
                                 candidate."Id" ASC
                        LIMIT 1))
                """);
            await ExecAsync(conn, $"DROP INDEX IF EXISTS \"{unique}\"");
            await ExecAsync(conn,
                $"CREATE UNIQUE INDEX \"{unique}\" ON \"IngestAttempts\" (\"NormalizedUrl\")");
            await ExecAsync(conn, "COMMIT");
        }
        catch
        {
            try { await ExecAsync(conn, "ROLLBACK"); } catch { /* preserve the original failure */ }
            throw;
        }

        if (duplicates > 0)
            log.LogWarning("Ingest attempts: removed {Count} duplicate row(s) by NormalizedUrl", duplicates);
        else
            log.LogInformation("Ingest attempts: unique index {Index} repaired", unique);
    }

    private static async Task<bool> IsUniqueIndexAsync(DbConnection conn, string table, string name)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA index_list(\"{table.Replace("\"", "\"\"", StringComparison.Ordinal)}\")";
        using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            if (string.Equals(reader.GetString(1), name, StringComparison.Ordinal))
                return reader.GetInt64(2) != 0;
        }
        return false;
    }

    private static async Task<bool> IndexExistsAsync(DbConnection conn, string name)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name=$n";
        var p = cmd.CreateParameter();
        p.ParameterName = "$n";
        p.Value = name;
        cmd.Parameters.Add(p);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync() ?? 0L) == 1;
    }

    /// <summary>
    /// Recreates a table with exactly the EF model shape: new table -> copy shared columns ->
    /// drop old -> rename. Indexes of the dropped table die with it, so every index of the model
    /// table is recreated afterwards. Foreign keys are disabled around the swap (PRAGMA
    /// foreign_keys is a no-op inside a transaction, so it is set before BEGIN) and restored after.
    /// </summary>
    private static async Task RebuildTableAsync(
        AppDbContext db, DbConnection conn, string table, ITable modelTable, List<string> physical, ILogger log)
    {
        var create = ExtractCreateTable(db, table)
            ?? throw new InvalidOperationException($"No CREATE TABLE statement for {table} in the EF model");
        var tmp = table + "__rebuild";
        var physicalSet = new HashSet<string>(physical, StringComparer.OrdinalIgnoreCase);
        var shared = modelTable.Columns.Select(c => c.Name).Where(physicalSet.Contains).ToList();
        if (shared.Count == 0) throw new InvalidOperationException($"{table} shares no column with the EF model");
        var list = string.Join(", ", shared.Select(c => $"\"{c}\""));

        await ExecAsync(conn, "PRAGMA foreign_keys=OFF");
        try
        {
            await ExecAsync(conn, "BEGIN IMMEDIATE");
            await ExecAsync(conn, create.Replace(
                $"CREATE TABLE \"{table}\"", $"CREATE TABLE \"{tmp}\"", StringComparison.Ordinal));
            await ExecAsync(conn, $"INSERT INTO \"{tmp}\" ({list}) SELECT {list} FROM \"{table}\"");
            await ExecAsync(conn, $"DROP TABLE \"{table}\"");
            await ExecAsync(conn, $"ALTER TABLE \"{tmp}\" RENAME TO \"{table}\"");
            await ExecAsync(conn, "COMMIT");
        }
        catch
        {
            try { await ExecAsync(conn, "ROLLBACK"); } catch { /* connection may already be unusable */ }
            throw;
        }
        finally { await ExecAsync(conn, "PRAGMA foreign_keys=ON"); }

        foreach (var index in modelTable.Indexes)
        {
            var cols = string.Join(", ", index.Columns.Select(c => $"\"{c.Name}\""));
            var unique = index.IsUnique ? "UNIQUE " : "";
            await ExecAsync(conn, $"DROP INDEX IF EXISTS \"{index.Name}\"");
            await ExecAsync(conn, $"CREATE {unique}INDEX \"{index.Name}\" ON \"{table}\" ({cols})");
        }
        log.LogInformation("Schema reconciled: table {Table} rebuilt to the EF model shape ({C} columns, {R} rows kept)",
            table, shared.Count, CountRows(conn, table));
    }

    private static long CountRows(DbConnection conn, string table)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM \"{table}\"";
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static string? ExtractCreateTable(AppDbContext db, string table)
    {
        var prefix = $"CREATE TABLE \"{table}\"";
        foreach (var statement in SplitStatements(db.Database.GenerateCreateScript()))
            if (statement.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return statement + ";";
        return null;
    }

    private static IEnumerable<string> SplitStatements(string script) =>
        script.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .Where(s => s.Length > 0);

    private static async Task ExecAsync(DbConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }
}
