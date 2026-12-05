using System.Globalization;
using System.IO.Compression;
using Microsoft.Data.Sqlite;
using TradingAgent.Core;
using TradingAgent.Core.Memory;
using TradingAgent.Core.Settings;

namespace TradingAgent.Data.Admin;

/// <summary>One entry of the log the app keeps in its database (warnings and errors).</summary>
public sealed record LogRow(long Id, long Timestamp, string Level, string Logger, string Message, string? Exception);

/// <summary>A table and how many rows it holds.</summary>
public sealed record TableInfo(string Name, long Rows);

/// <summary>A copy of the database, and of the memory service's files, made with "Back up now".</summary>
public sealed record BackupFile(string Path, string Name, long Size, DateTime CreatedUtc);

/// <summary>A kind of data the user can delete as a whole.</summary>
public sealed record DataCategory(string Key, string Label, long Rows);

/// <summary>A backup could not be made; the message says why, in a sentence fit to show.</summary>
public sealed class BackupException : Exception
{
    public BackupException()
    {
    }

    public BackupException(string message)
        : base(message)
    {
    }

    public BackupException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// What the Admin page does: read the log, look at the database, back it up and restore it, and
/// delete whole kinds of data.
/// </summary>
/// <remarks>
/// <para>
/// A restore cannot replace a database that is open. So it is asked for here and done at the next
/// start, before anything opens the file: <see cref="ApplyPendingRestore"/>. The database that is
/// replaced is kept next to the new one, so a restore can itself be undone by hand.
/// </para>
/// <para>
/// <b>A backup holds the memory service's files too</b>, in one zip with the database: the store of the
/// memory kit and the ledger of what the app fed it (a table of the database) belong together. A
/// database put back without the store it describes would leave the ledger pointing at items the kit
/// does not hold. Backups made before this (a bare <c>.db</c>) still restore; the kit then starts with a
/// new store and is fed everything again.
/// </para>
/// </remarks>
/// <param name="database">The app's database.</param>
/// <param name="paths">Where the database, the memory kit's folder and the backups are.</param>
/// <param name="time">Names the backups.</param>
/// <param name="settings">Receives <see cref="SettingKeys.MemoryProviderForgetFacts"/> when all memories are deleted.</param>
/// <param name="memoryService">
/// Stops the memory kit while its files are copied. Null where nothing runs the kit (tests of the
/// database alone); the app always gives it.
/// </param>
public sealed class AdminStore(Database database, AppPaths paths, TimeProvider time, ISettingsStore settings, IMemoryServicePause? memoryService = null)
{
    /// <summary>The name of the database in a backup zip.</summary>
    public const string DatabaseEntry = "trading-agent.db";

    /// <summary>The start of every name of the memory kit's files in a backup zip.</summary>
    public const string MemoryKitPrefix = "memory-kit/";

    /// <summary>Said when the memory service could not be stopped for the copy in time.</summary>
    public const string MemoryServiceBusy =
        "The backup was not made: the memory service did not pause in time. Try again in a moment.";

    /// <summary>Said when the memory service's store was left in the middle of a write.</summary>
    public const string MemoryStoreMidWrite =
        "The backup was not made: the memory service's files were left in the middle of a write. Try again in a moment.";

    /// <summary>The most bytes a backup may unpack to, all entries together.</summary>
    /// <remarks>Far above any real database of this app; a zip that claims more is not one of its backups.</remarks>
    public const long MaxRestoreBytes = 8L * 1024 * 1024 * 1024;

    /// <summary>The folder next to the data a restore unpacks a zip into.</summary>
    public const string RestoreStagingFolder = "restore-staging";

    /// <summary>Where a restore that failed puts the memory kit's folder it had placed, on its way back.</summary>
    public const string RestoreFailedFolder = ".restore-failed";

    /// <summary>
    /// Why a restore that failed could not put everything back: the app would run on a database and a
    /// memory kit store of two different moments.
    /// </summary>
    public const string RestoreNotUndone =
        "The restore failed, and the database and the memory service's files from before it could not all be put back.";

    /// <summary>The longest wait for the memory service to stop for a backup.</summary>
    /// <remarks>
    /// It lets a call under way finish for three seconds (<c>MemoryKitLauncher.GracefulExit</c>), then
    /// ends the kit by force. This leaves room for that and for the process to go.
    /// </remarks>
    public static readonly TimeSpan MemoryServicePauseLimit = TimeSpan.FromSeconds(20);

    /// <summary>
    /// The memory kit's files a backup holds, relative to its folder: the two stores, the state that says
    /// which embedding model built them, and the file the library inside the kit keeps. Not the home
    /// folder, and nothing else: the kit makes the rest again.
    /// </summary>
    public static readonly IReadOnlyList<string> MemoryKitFiles =
        ["store/vectors.db", "store/vectors_entities.db", "store/state.json", "mem0/config.json"];

    private static readonly (string Key, string Label, string[] Tables)[] _categories =
    [
        ("chats", "Chats and task runs", ["agent_sessions"]),
        ("memories", "Memories", ["agent_memories"]),
        ("strategies", "Strategies", ["strategies", "strategy_knowledge", "strategy_discovery_cycles"]),
        ("lessons", "Trade lessons and patterns", ["trade_lessons", "trading_patterns"]),
        ("news", "News articles", ["news_articles"]),
        ("tasks", "Scheduled tasks", ["agent_tasks"]),
        ("notifications", "Notifications", ["notifications"]),
        ("logs", "Log entries", ["logs"]),
    ];

    private static readonly byte[] _sqliteHeader = "SQLite format 3\0"u8.ToArray();

    private static readonly byte[] _zipHeader = [0x50, 0x4B, 0x03, 0x04];

    /// <summary>The files SQLite keeps beside a database: what is not yet written into it belongs to it.</summary>
    private static readonly string[] _databaseCompanions = ["-wal", "-shm"];

    /// <summary>Guards <see cref="_backingUp"/> and the making of a backup's staging folder.</summary>
    private readonly Lock _stagingGate = new();

    /// <summary>Backups under way in this instance; leftovers are removed only when none runs.</summary>
    private int _backingUp;

    /// <summary>The backup that replaces the database at the next start; null when none is asked for.</summary>
    public string? PendingRestore =>
        File.Exists(paths.RestoreMarkerFile) && File.ReadAllText(paths.RestoreMarkerFile).Trim() is { Length: > 0 } path ? path : null;

    /// <summary>
    /// Puts a backup in the place of the database, and of the memory kit's folder, when a restore was
    /// asked for. Call before the database is opened and before any service starts. Returns true when a
    /// backup was put in place.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The memory kit cannot run at this point: it is a child process of this app, started only by the
    /// memory service once the background services start, and the app runs once per user (the single
    /// instance guard is taken before this is called). A kit left by an app that crashed is ended with it
    /// (a job object); should one still hold its files, moving its folder fails and nothing is restored.
    /// </para>
    /// <para>
    /// From a zip: every entry is checked before anything is written (<see cref="CheckEntries"/>), then
    /// everything is unpacked next to the data, and only then are the database and the kit's folder
    /// replaced, each kept as <c>.before-restore</c>. From a bare <c>.db</c>, made before backups held the
    /// kit: the kit's folder is moved aside the same way, so the kit starts with a new store. A new store
    /// makes the memory service forget the ledger the old database brought and feed everything again
    /// (<c>Mem0Service</c>, when the kit reports no store).
    /// </para>
    /// </remarks>
    public static bool ApplyPendingRestore(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        // Nothing of the app runs yet, so whatever a backup or a restore left behind is a leftover.
        RemoveLeftovers(paths);
        if (!File.Exists(paths.RestoreMarkerFile))
        {
            return false;
        }

        try
        {
            var backup = File.ReadAllText(paths.RestoreMarkerFile).Trim();
            if (!IsBackup(paths, backup))
            {
                return false;
            }

            return IsZip(backup) ? RestoreZip(paths, backup) : RestoreDatabase(paths, backup);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // The app starts with the database it has.
            return false;
        }
        finally
        {
            try
            {
                File.Delete(paths.RestoreMarkerFile);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Tried again at the next start.
            }
        }
    }

    /// <summary>The newest log entries, of one level or of all, that hold <paramref name="text"/>.</summary>
    public IReadOnlyList<LogRow> Logs(string? level, string? text, int limit) =>
        database.Query(
            """
            SELECT id, ts, level, logger, message, exception FROM logs
            WHERE ($level IS NULL OR level = $level)
              AND ($text IS NULL OR message LIKE $text ESCAPE '\' OR logger LIKE $text ESCAPE '\' OR exception LIKE $text ESCAPE '\')
            ORDER BY id DESC
            LIMIT $limit;
            """,
            reader => new LogRow(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.Text(5)),
            ("$level", string.IsNullOrWhiteSpace(level) ? null : level),
            ("$text", string.IsNullOrWhiteSpace(text) ? null : "%" + text.Trim().Replace(@"\", @"\\", StringComparison.Ordinal).Replace("%", @"\%", StringComparison.Ordinal).Replace("_", @"\_", StringComparison.Ordinal) + "%"),
            ("$limit", limit));

    /// <summary>The tables of the database with their row counts. The inner tables of the search indexes are left out.</summary>
    public IReadOnlyList<TableInfo> Tables()
    {
        var names = database.Query(
            "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' AND name NOT LIKE '%_fts%' ORDER BY name;",
            reader => reader.GetString(0));
        // The names come from the database's own catalog, not from a person.
        return [.. names.Select(name => new TableInfo(name, database.Number($"SELECT count(*) FROM \"{name}\";")))];
    }

    /// <summary>Size of the database file and its write-ahead log, in bytes.</summary>
    public long FileSize() =>
        new[] { database.DatabaseFile, database.DatabaseFile + "-wal" }.Where(File.Exists).Sum(file => new FileInfo(file).Length);

    /// <summary>Asks SQLite to check the file. "ok" when nothing is wrong.</summary>
    public string CheckIntegrity() =>
        string.Join("; ", database.Query("PRAGMA integrity_check;", reader => reader.GetString(0)));

    /// <summary>Rewrites the file without the space deleted rows left behind.</summary>
    public void Compact() => database.Execute("VACUUM;");

    /// <summary>
    /// Writes a zip into the backup folder: the database, and the memory kit's files when it has any.
    /// </summary>
    /// <exception cref="BackupException">The memory service could not be held still; nothing was written.</exception>
    /// <remarks>
    /// <para>
    /// The kit is stopped (<see cref="IMemoryServicePause"/>) before anything is copied and started again
    /// as soon as its files and the database are copied; the zip is written from those copies after. The
    /// database is copied inside the pause too, so that the ledger in it and the kit's store are of the
    /// same moment.
    /// </para>
    /// <para>
    /// A kit ended by force in the middle of a write leaves a journal next to its store. A copy of the
    /// store without it would be torn, so the backup is refused then rather than made.
    /// </para>
    /// </remarks>
    public async Task<BackupFile> BackUpAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(paths.BackupDirectory);
        var name = string.Create(CultureInfo.InvariantCulture, $"trading-agent-{time.GetUtcNow():yyyyMMdd-HHmmss}.zip");
        var path = Path.Combine(paths.BackupDirectory, name);
        var staging = Path.Combine(paths.BackupDirectory, "." + Guid.NewGuid().ToString("N") + ".staging");
        var partial = path + ".partial";
        lock (_stagingGate)
        {
            if (_backingUp == 0)
            {
                // A copy of the database and of the kit's store left by a backup the app did not finish.
                RemoveLeftovers(paths);
            }

            // Made under the same lock: a second backup that starts now must not take this folder for a leftover.
            Directory.CreateDirectory(staging);
            _backingUp++;
        }

        try
        {
            var stagedDatabase = Path.Combine(staging, DatabaseEntry);
            var stagedKit = new List<string>();
            IAsyncDisposable? pause = null;
            if (memoryService is not null && Directory.Exists(paths.MemoryKitDirectory))
            {
                try
                {
                    pause = await memoryService.PauseAsync(MemoryServicePauseLimit, cancellationToken).ConfigureAwait(false);
                }
                catch (TimeoutException ex)
                {
                    throw new BackupException(MemoryServiceBusy, ex);
                }
            }

            try
            {
                if (Directory.Exists(Path.Combine(paths.MemoryKitDirectory, "store"))
                    && Directory.EnumerateFiles(Path.Combine(paths.MemoryKitDirectory, "store")).Any(IsJournal))
                {
                    throw new BackupException(MemoryStoreMidWrite);
                }

                foreach (var file in MemoryKitFiles)
                {
                    var source = Path.Combine(paths.MemoryKitDirectory, file);
                    if (File.Exists(source))
                    {
                        var target = Path.Combine(staging, "memory-kit", file);
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        File.Copy(source, target);
                        stagedKit.Add(file);
                    }
                }

                // A consistent copy while the app keeps writing. The path is the app's own, not typed by anybody.
                database.Execute("VACUUM INTO $path;", ("$path", stagedDatabase));
            }
            finally
            {
                if (pause is not null)
                {
                    await pause.DisposeAsync().ConfigureAwait(false);
                }
            }

            using (var zip = ZipFile.Open(partial, ZipArchiveMode.Create))
            {
                zip.CreateEntryFromFile(stagedDatabase, DatabaseEntry, CompressionLevel.Optimal);
                foreach (var file in stagedKit)
                {
                    zip.CreateEntryFromFile(Path.Combine(staging, "memory-kit", file), MemoryKitPrefix + file, CompressionLevel.Optimal);
                }
            }

            File.Move(partial, path);
            var written = new FileInfo(path);
            return new BackupFile(path, name, written.Length, written.CreationTimeUtc);
        }
        finally
        {
            DeleteQuietly(staging);
            File.Delete(partial);
            lock (_stagingGate)
            {
                _backingUp--;
            }
        }
    }

    /// <summary>The backups in the backup folder, newest first: zips, and the bare databases of before.</summary>
    public IReadOnlyList<BackupFile> Backups() =>
        Directory.Exists(paths.BackupDirectory)
            ? [.. new DirectoryInfo(paths.BackupDirectory)
                .EnumerateFiles()
                .Where(file => file.Extension.Equals(".zip", StringComparison.OrdinalIgnoreCase) || file.Extension.Equals(".db", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(file => file.CreationTimeUtc)
                .Select(file => new BackupFile(file.FullName, file.Name, file.Length, file.CreationTimeUtc))]
            : [];

    /// <summary>Deletes a backup. Only a file in the backup folder is ever deleted.</summary>
    public bool DeleteBackup(string path)
    {
        if (!IsBackup(paths, path))
        {
            return false;
        }

        File.Delete(path);
        if (PendingRestore == path)
        {
            CancelRestore();
        }

        return true;
    }

    /// <summary>Asks for a backup to replace the database at the next start. False when the file is not a backup of this app.</summary>
    /// <remarks>A zip is checked in full here already, so that one that would be refused at the start is refused now.</remarks>
    public bool RequestRestore(string path)
    {
        if (!IsBackup(paths, path))
        {
            return false;
        }

        File.WriteAllText(paths.RestoreMarkerFile, path);
        return true;
    }

    public void CancelRestore() => File.Delete(paths.RestoreMarkerFile);

    public IReadOnlyList<DataCategory> Categories() =>
        [.. _categories.Select(category => new DataCategory(
            category.Key,
            category.Label,
            category.Tables.Sum(table => database.Number($"SELECT count(*) FROM {table};"))))];

    /// <summary>Deletes everything of one kind. Returns how many rows were removed; -1 for a kind that does not exist.</summary>
    /// <remarks>
    /// <para>
    /// What the memory service holds of the deleted items is removed by its feeder, which finds them by
    /// the ledger at its next pass. The facts it extracted from chats are not items of the app, so
    /// deleting the memories also asks it to forget those, by a setting kept in the database
    /// (<see cref="SettingKeys.MemoryProviderForgetFacts"/>): a ready service wipes them, one that is off
    /// or down has its store removed from the disk at once.
    /// </para>
    /// <para>
    /// The setting is saved before the deletion commits. Should the app stop between the two, the facts
    /// are forgotten while the memories stay, which is the safe side; the other order would keep the facts
    /// of memories the user deleted.
    /// </para>
    /// </remarks>
    public long Delete(string key)
    {
        var category = _categories.FirstOrDefault(candidate => candidate.Key == key);
        if (category.Tables is null)
        {
            return -1;
        }

        if (category.Key == "memories")
        {
            settings.SetValue(SettingKeys.MemoryProviderForgetFacts, true);
        }

        long removed = 0;
        using (var connection = database.Open())
        using (var transaction = connection.BeginTransaction())
        {
            foreach (var table in category.Tables)
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = $"DELETE FROM {table};";
                removed += command.ExecuteNonQuery();
            }

            transaction.Commit();
        }

        return removed;
    }

    /// <summary>
    /// Checks every entry of a backup zip without unpacking anything. Null when the zip is fit to
    /// restore; otherwise why not, for a test or a log.
    /// </summary>
    /// <remarks>
    /// Only <see cref="DatabaseEntry"/> and the names of <see cref="MemoryKitFiles"/> under
    /// <see cref="MemoryKitPrefix"/>, each once, are taken, so no name can climb out of its folder. The
    /// rules for that are checked first anyway, so that a hostile zip is named as such. The sizes the zip
    /// declares must add up to at most <see cref="MaxRestoreBytes"/>; unpacking holds every entry to its
    /// declared size.
    /// </remarks>
    internal static string? CheckEntries(ZipArchive zip)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        long total = 0;
        foreach (var entry in zip.Entries)
        {
            var name = entry.FullName;
            if (name.Length == 0 || name.Contains('\\', StringComparison.Ordinal) || name.Contains(':', StringComparison.Ordinal)
                || name.StartsWith('/') || Path.IsPathRooted(name) || name.Split('/').Any(part => part is "" or "." or ".."))
            {
                return "an entry has a path that is not allowed";
            }

            if (name != DatabaseEntry && !(name.StartsWith(MemoryKitPrefix, StringComparison.Ordinal) && MemoryKitFiles.Contains(name[MemoryKitPrefix.Length..], StringComparer.Ordinal)))
            {
                return "an entry is not part of a backup";
            }

            if (!seen.Add(name))
            {
                return "an entry is there twice";
            }

            if (entry.Length < 0 || entry.Length > MaxRestoreBytes - total)
            {
                return "the entries are too large";
            }

            total += entry.Length;
        }

        return seen.Contains(DatabaseEntry) ? null : "there is no database";
    }

    /// <summary>True for a backup inside the app's backup folder: an SQLite file, or a zip whose entries pass <see cref="CheckEntries"/>.</summary>
    private static bool IsBackup(AppPaths paths, string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return false;
        }

        var folder = Path.GetFullPath(paths.BackupDirectory) + Path.DirectorySeparatorChar;
        if (!Path.GetFullPath(path).StartsWith(folder, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            if (!IsZip(path))
            {
                return StartsWith(path, _sqliteHeader);
            }

            if (!StartsWith(path, _zipHeader))
            {
                return false;
            }

            using var zip = ZipFile.OpenRead(path);
            if (CheckEntries(zip) is not null)
            {
                return false;
            }

            using var stream = zip.GetEntry(DatabaseEntry)!.Open();
            var header = new byte[_sqliteHeader.Length];
            return stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) == header.Length && header.AsSpan().SequenceEqual(_sqliteHeader);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return false;
        }
    }

    private static bool IsZip(string path) => Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase);

    private static bool StartsWith(string path, byte[] expected)
    {
        using var file = File.OpenRead(path);
        var header = new byte[expected.Length];
        return file.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) == header.Length && header.AsSpan().SequenceEqual(expected);
    }

    private static bool IsJournal(string file) =>
        file.EndsWith("-journal", StringComparison.OrdinalIgnoreCase) || file.EndsWith("-wal", StringComparison.OrdinalIgnoreCase);

    /// <summary>A backup made before backups held the memory kit: the kit's folder goes aside, then the database is replaced.</summary>
    private static bool RestoreDatabase(AppPaths paths, string backup)
    {
        PutInPlace(paths, () => File.Copy(backup, paths.DatabaseFile, overwrite: true), newKit: null);
        return true;
    }

    /// <summary>A zip: checked, unpacked next to the data, then put in place of the database and of the kit's folder together.</summary>
    private static bool RestoreZip(AppPaths paths, string backup)
    {
        var staging = Path.Combine(paths.DataDirectory, RestoreStagingFolder);
        DeleteQuietly(staging);
        try
        {
            using (var zip = ZipFile.OpenRead(backup))
            {
                if (CheckEntries(zip) is not null)
                {
                    return false;
                }

                var root = Path.GetFullPath(staging) + Path.DirectorySeparatorChar;
                foreach (var entry in zip.Entries)
                {
                    var target = Path.GetFullPath(Path.Combine(staging, entry.FullName));
                    if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    if (!Unpack(entry, target))
                    {
                        return false;
                    }
                }
            }

            var database = Path.Combine(staging, DatabaseEntry);
            if (!StartsWith(database, _sqliteHeader))
            {
                return false;
            }

            var kit = Path.Combine(staging, "memory-kit");
            PutInPlace(paths, () => File.Move(database, paths.DatabaseFile), Directory.Exists(kit) ? kit : null);
            return true;
        }
        finally
        {
            DeleteQuietly(staging);
        }
    }

    /// <summary>Writes one entry, and no more bytes than it declared. False when it holds more.</summary>
    private static bool Unpack(ZipArchiveEntry entry, string target)
    {
        using var input = entry.Open();
        using var output = File.Create(target);
        var buffer = new byte[81920];
        long left = entry.Length;
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (read > left)
            {
                return false;
            }

            output.Write(buffer, 0, read);
            left -= read;
        }

        return left == 0;
    }

    /// <summary>
    /// Moves the memory kit's folder and the database aside, puts <paramref name="newKit"/> in the kit's
    /// place (when there is one), then runs <paramref name="placeDatabase"/>, which puts the backup's
    /// database in place. When any step fails, both are put back as they were: everything or nothing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The kit's folder goes first: when it cannot be moved (a kit that still runs), nothing is restored.
    /// A step that fails later (a full disk, a file a scanner holds) undoes the steps before it, so the
    /// database and the kit's store never come from two different moments: a ledger that describes
    /// another store would point at copies the kit does not hold, and miss the ones it does.
    /// </para>
    /// <para>
    /// On the way back the kit's folder this placed is renamed aside (<see cref="RestoreFailedFolder"/>),
    /// not deleted: a delete can fail half way on one file and leave the folder in the old one's place.
    /// When the way back still cannot be completed, the exception says so (<see cref="RestoreNotUndone"/>).
    /// </para>
    /// <para><c>internal</c> for tests, which make a step fail.</para>
    /// </remarks>
    /// <exception cref="IOException">
    /// A step failed. Everything is back as it was, or the message is <see cref="RestoreNotUndone"/>.
    /// </exception>
    internal static void PutInPlace(AppPaths paths, Action placeDatabase, string? newKit)
    {
        var kitAside = MoveAside(paths.MemoryKitDirectory);
        var databaseMoving = false;
        var kitPlaced = false;
        var placing = false;
        try
        {
            ClearDatabaseAside(paths);
            databaseMoving = true;
            MoveDatabaseAside(paths);
            if (newKit is not null)
            {
                Directory.Move(newKit, paths.MemoryKitDirectory);
                kitPlaced = true;
            }

            placing = true;
            placeDatabase();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Every step of the way back is tried, whatever one of them does.
            if (placing)
            {
                Quietly(() => File.Delete(paths.DatabaseFile));
            }

            if (databaseMoving)
            {
                Quietly(() => PutDatabaseBack(paths));
            }

            if (kitPlaced)
            {
                var failed = Path.Combine(paths.DataDirectory, RestoreFailedFolder);
                DeleteQuietly(failed);
                Quietly(() => Directory.Move(paths.MemoryKitDirectory, failed));
            }

            if (kitAside && !Directory.Exists(paths.MemoryKitDirectory))
            {
                Quietly(() => Directory.Move(paths.MemoryKitDirectory + ".before-restore", paths.MemoryKitDirectory));
            }

            if (kitPlaced)
            {
                // Out of the way now; what cannot go yet goes at the next start (RemoveLeftovers).
                DeleteQuietly(Path.Combine(paths.DataDirectory, RestoreFailedFolder));
            }

            if (!IsBack(paths, databaseMoving, kitAside))
            {
                throw new IOException(RestoreNotUndone, ex);
            }

            throw;
        }
    }

    /// <summary>
    /// True when the way back of <see cref="PutInPlace"/> is complete: nothing of the database waits
    /// aside, and the kit's folder is the one from before (or none, when there was none).
    /// </summary>
    private static bool IsBack(AppPaths paths, bool databaseMoved, bool kitWasThere)
    {
        var aside = paths.DatabaseFile + ".before-restore";
        var databaseBack = !databaseMoved || _databaseCompanions.Prepend(string.Empty).All(suffix => !File.Exists(aside + suffix));
        var kitBack = kitWasThere
            ? Directory.Exists(paths.MemoryKitDirectory) && !Directory.Exists(paths.MemoryKitDirectory + ".before-restore")
            : !Directory.Exists(paths.MemoryKitDirectory);
        return databaseBack && kitBack;
    }

    /// <summary>Removes the database a restore before put aside, with its companions, to make room.</summary>
    private static void ClearDatabaseAside(AppPaths paths)
    {
        foreach (var suffix in _databaseCompanions.Prepend(string.Empty))
        {
            File.Delete(paths.DatabaseFile + ".before-restore" + suffix);
        }
    }

    /// <summary>
    /// Moves the database aside as <c>.before-restore</c>, with what was not yet written into it (its
    /// write-ahead log). Call after <see cref="ClearDatabaseAside"/>.
    /// </summary>
    private static void MoveDatabaseAside(AppPaths paths)
    {
        // The log goes along: what was not yet written into the old file belongs to the old file, and
        // SQLite finds it next to it by name.
        foreach (var suffix in _databaseCompanions.Prepend(string.Empty))
        {
            if (File.Exists(paths.DatabaseFile + suffix))
            {
                File.Move(paths.DatabaseFile + suffix, paths.DatabaseFile + ".before-restore" + suffix);
            }
        }
    }

    /// <summary>Puts back what <see cref="MoveDatabaseAside"/> moved.</summary>
    private static void PutDatabaseBack(AppPaths paths)
    {
        var aside = paths.DatabaseFile + ".before-restore";
        foreach (var suffix in _databaseCompanions.Prepend(string.Empty))
        {
            if (File.Exists(aside + suffix) && !File.Exists(paths.DatabaseFile + suffix))
            {
                File.Move(aside + suffix, paths.DatabaseFile + suffix);
            }
        }
    }

    /// <summary>
    /// Removes what a backup or a restore left when the app stopped in the middle of it: the staging
    /// folders, which hold a copy of the database and of the kit's store, and a zip not finished.
    /// </summary>
    /// <remarks>
    /// Called at the start, before anything else runs, and before a backup when no other one runs. A copy
    /// left there would keep data the user may delete since, and take room for nothing.
    /// </remarks>
    internal static void RemoveLeftovers(AppPaths paths)
    {
        DeleteQuietly(Path.Combine(paths.DataDirectory, RestoreStagingFolder));
        DeleteQuietly(Path.Combine(paths.DataDirectory, RestoreFailedFolder));
        if (!Directory.Exists(paths.BackupDirectory))
        {
            return;
        }

        try
        {
            foreach (var folder in Directory.EnumerateDirectories(paths.BackupDirectory, "*.staging"))
            {
                DeleteQuietly(folder);
            }

            foreach (var file in Directory.EnumerateFiles(paths.BackupDirectory, "*.partial"))
            {
                Quietly(() => File.Delete(file));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Tried again at the next start or backup.
        }
    }

    private static void Quietly(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // One step of a clean-up or a way back; the others are still tried.
        }
    }

    /// <summary>Moves a folder aside as <c>.before-restore</c>, in place of the one a restore before left. False when there is none.</summary>
    private static bool MoveAside(string folder)
    {
        if (!Directory.Exists(folder))
        {
            return false;
        }

        var aside = folder + ".before-restore";
        if (Directory.Exists(aside))
        {
            Directory.Delete(aside, recursive: true);
        }

        Directory.Move(folder, aside);
        return true;
    }

    private static void DeleteQuietly(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leftover of a backup or a restore takes room and nothing else; the next one starts clean.
        }
    }
}
