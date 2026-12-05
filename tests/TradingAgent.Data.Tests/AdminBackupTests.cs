using System.Buffers.Binary;
using System.IO.Compression;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using TradingAgent.Core;
using TradingAgent.Core.Memory;
using TradingAgent.Core.Settings;
using TradingAgent.Data.Admin;
using TradingAgent.Data.Knowledge;
using Xunit;

namespace TradingAgent.Data.Tests;

/// <summary>A backup holds the database and the memory kit's files, and a restore puts both back, or nothing.</summary>
public sealed class AdminBackupTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "trading-agent-tests", Guid.NewGuid().ToString("N"));
    private readonly ManualTimeProvider _time = new(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
    private readonly AppPaths _paths;
    private readonly Database _database;
    private readonly FakePause _pause = new();
    private readonly AdminStore _admin;

    public AdminBackupTests()
    {
        _paths = new AppPaths(_root, isDevelopmentBuild: false);
        _paths.EnsureCreated();
        _database = new Database(_paths.DatabaseFile);
        _database.Initialize();
        _admin = new AdminStore(_database, _paths, _time, new SqliteSettingsStore(_database, _time, NullLogger<SqliteSettingsStore>.Instance), _pause);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Kit => _paths.MemoryKitDirectory;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temp folder is harmless.
        }
    }

    [Fact]
    public async Task A_backup_holds_the_database_and_the_kits_files_and_a_restore_puts_both_back_byte_for_byte()
    {
        var memories = new MemoryRepository(_database, _time);
        memories.Add("general", "In the backup.", MemoryOrigin.User);
        WriteKit("store/vectors.db", 1);
        WriteKit("store/vectors_entities.db", 2);
        WriteKit("store/state.json", 3);
        WriteKit("mem0/config.json", 4);
        WriteKit("home/.npmrc", 5);
        WriteKit("store/notes.txt", 6);
        // The kit's last write as it stops; and a write after it started again, which the backup must not hold.
        _pause.OnPause = () => WriteKit("store/vectors.db", 7);
        _pause.OnResume = () => WriteKit("store/vectors.db", 8);

        var backup = await _admin.BackUpAsync(Ct);

        Assert.Equal(["pause", "resume"], _pause.Calls);
        Assert.EndsWith(".zip", backup.Path, StringComparison.Ordinal);
        Assert.Equal(backup.Path, Assert.Single(_admin.Backups()).Path);
        using (var zip = ZipFile.OpenRead(backup.Path))
        {
            Assert.Equal(
                ["memory-kit/mem0/config.json", "memory-kit/store/state.json", "memory-kit/store/vectors.db", "memory-kit/store/vectors_entities.db", "trading-agent.db"],
                zip.Entries.Select(entry => entry.FullName).Order(StringComparer.Ordinal));
        }

        Assert.Equal([backup.Path], Directory.EnumerateFileSystemEntries(_paths.BackupDirectory));
        var saved = new Dictionary<string, byte[]>
        {
            ["store/vectors.db"] = Bytes(7),
            ["store/vectors_entities.db"] = Bytes(2),
            ["store/state.json"] = Bytes(3),
            ["mem0/config.json"] = Bytes(4),
        };

        // Life goes on after the backup.
        memories.Add("general", "After the backup.", MemoryOrigin.User);
        WriteKit("store/vectors_entities.db", 9);
        WriteKit("store/later.db", 10);
        Assert.True(_admin.RequestRestore(backup.Path));
        SqliteConnection.ClearAllPools();

        Assert.True(AdminStore.ApplyPendingRestore(_paths));

        var restored = new Database(_paths.DatabaseFile);
        restored.Initialize();
        Assert.Equal("In the backup.", Assert.Single(new MemoryRepository(restored, _time).List(null, 10)).Content);
        Assert.Equal(saved.Keys.Order(StringComparer.Ordinal), KitFiles(Kit));
        foreach (var (file, bytes) in saved)
        {
            Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(Kit, file)));
        }

        // What was replaced is kept next to it, both of them.
        Assert.True(File.Exists(_paths.DatabaseFile + ".before-restore"));
        Assert.Equal(Bytes(10), File.ReadAllBytes(Path.Combine(Kit + ".before-restore", "store", "later.db")));
        Assert.True(File.Exists(Path.Combine(Kit + ".before-restore", "home", ".npmrc")));
        Assert.False(Directory.Exists(Path.Combine(_paths.DataDirectory, "restore-staging")));
    }

    [Fact]
    public async Task Without_a_kit_folder_the_backup_holds_the_database_only_and_nothing_is_paused()
    {
        var backup = await _admin.BackUpAsync(Ct);

        Assert.Empty(_pause.Calls);
        using var zip = ZipFile.OpenRead(backup.Path);
        Assert.Equal(AdminStore.DatabaseEntry, Assert.Single(zip.Entries).FullName);
    }

    [Fact]
    public async Task A_service_that_cannot_pause_in_time_fails_the_backup_with_a_sentence_and_writes_nothing()
    {
        WriteKit("store/vectors.db", 1);
        _pause.Refuse = true;

        var failed = await Assert.ThrowsAsync<BackupException>(() => _admin.BackUpAsync(Ct));

        Assert.Equal(AdminStore.MemoryServiceBusy, failed.Message);
        Assert.Equal(["pause"], _pause.Calls);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_paths.BackupDirectory));
    }

    [Fact]
    public async Task A_store_left_in_the_middle_of_a_write_is_not_copied_and_the_service_goes_on()
    {
        WriteKit("store/vectors.db", 1);
        WriteKit("store/vectors.db-journal", 2);

        var failed = await Assert.ThrowsAsync<BackupException>(() => _admin.BackUpAsync(Ct));

        Assert.Equal(AdminStore.MemoryStoreMidWrite, failed.Message);
        Assert.Equal(["pause", "resume"], _pause.Calls);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_paths.BackupDirectory));
    }

    [Fact]
    public void A_bare_database_of_before_still_restores_and_the_kit_folder_is_moved_aside()
    {
        new MemoryRepository(_database, _time).Add("general", "In the old backup.", MemoryOrigin.User);
        new SqliteMemoryProviderLedger(_database, _time).Record("mem0", KnowledgeKinds.Memory, "m1", ["kit-1"]);
        Directory.CreateDirectory(_paths.BackupDirectory);
        var old = Path.Combine(_paths.BackupDirectory, "trading-agent-20261101-120000.db");
        _database.Execute("VACUUM INTO $path;", ("$path", old));
        new MemoryRepository(_database, _time).Add("general", "Later.", MemoryOrigin.User);
        WriteKit("store/vectors.db", 1);

        Assert.Equal(old, Assert.Single(_admin.Backups()).Path);
        Assert.True(_admin.RequestRestore(old));
        SqliteConnection.ClearAllPools();
        Assert.True(AdminStore.ApplyPendingRestore(_paths));

        var restored = new Database(_paths.DatabaseFile);
        restored.Initialize();
        Assert.Equal("In the old backup.", Assert.Single(new MemoryRepository(restored, _time).List(null, 10)).Content);
        // The kit starts with no store at all; the memory service then forgets the ledger the old
        // database brought (Mem0ServiceTests: A_kit_with_no_store_...) and everything is fed again.
        Assert.False(Directory.Exists(Kit));
        Assert.Equal(Bytes(1), File.ReadAllBytes(Path.Combine(Kit + ".before-restore", "store", "vectors.db")));
        Assert.True(File.Exists(_paths.DatabaseFile + ".before-restore"));
    }

    [Fact]
    public void A_kit_whose_folder_cannot_be_moved_stops_the_whole_restore()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "A folder holding an open file cannot be moved on Windows only.");
        var old = Path.Combine(_paths.BackupDirectory, "trading-agent-20261101-120000.db");
        Directory.CreateDirectory(_paths.BackupDirectory);
        _database.Execute("VACUUM INTO $path;", ("$path", old));
        WriteKit("store/vectors.db", 1);
        Assert.True(_admin.RequestRestore(old));
        SqliteConnection.ClearAllPools();
        var before = File.ReadAllBytes(_paths.DatabaseFile);

        // As a kit that still runs would: a file of the folder is open.
        using (new FileStream(Path.Combine(Kit, "store", "vectors.db"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.False(AdminStore.ApplyPendingRestore(_paths));
        }

        Assert.Equal(before, File.ReadAllBytes(_paths.DatabaseFile));
        Assert.False(File.Exists(_paths.DatabaseFile + ".before-restore"));
        Assert.Equal(Bytes(1), File.ReadAllBytes(Path.Combine(Kit, "store", "vectors.db")));
    }

    [Theory]
    [InlineData("../escape.txt")]
    [InlineData("memory-kit/../../escape.txt")]
    [InlineData("/escape.txt")]
    [InlineData("C:/escape.txt")]
    [InlineData(@"memory-kit\store\vectors.db")]
    [InlineData("memory-kit/home/.npmrc")]
    [InlineData("memory-kit/store/")]
    [InlineData("memory-kit//store/vectors.db")]
    [InlineData("notes.txt")]
    [InlineData("trading-agent.db")]
    [InlineData("no database")]
    [InlineData("huge")]
    public void A_hostile_zip_is_refused_and_changes_nothing(string hostile)
    {
        WriteKit("store/vectors.db", 1);
        var backup = Path.Combine(_paths.BackupDirectory, "trading-agent-20261101-120000.zip");
        Directory.CreateDirectory(_paths.BackupDirectory);
        var database = Path.Combine(_root, "copy.db");
        _database.Execute("VACUUM INTO $path;", ("$path", database));
        using (var zip = ZipFile.Open(backup, ZipArchiveMode.Create))
        {
            if (hostile != "no database")
            {
                zip.CreateEntryFromFile(database, AdminStore.DatabaseEntry, CompressionLevel.NoCompression);
            }

            if (hostile is "huge" or "no database")
            {
                foreach (var file in AdminStore.MemoryKitFiles.Take(3))
                {
                    using var stream = zip.CreateEntry(AdminStore.MemoryKitPrefix + file, CompressionLevel.NoCompression).Open();
                    stream.Write(Bytes(2));
                }
            }
            else
            {
                // A second database entry is "trading-agent.db" twice.
                using var stream = zip.CreateEntry(hostile, CompressionLevel.NoCompression).Open();
                stream.Write(Bytes(2));
            }
        }

        if (hostile == "huge")
        {
            // Each entry now says it unpacks to almost 4 GB.
            DeclareSizes(backup, 0xFFFF_FFF0);
        }

        SqliteConnection.ClearAllPools();
        var before = File.ReadAllBytes(_paths.DatabaseFile);

        Assert.False(_admin.RequestRestore(backup));
        Assert.Null(_admin.PendingRestore);
        // A marker written by hand is not obeyed either: the zip is checked again at the start.
        File.WriteAllText(_paths.RestoreMarkerFile, backup);
        Assert.False(AdminStore.ApplyPendingRestore(_paths));

        Assert.Equal(before, File.ReadAllBytes(_paths.DatabaseFile));
        Assert.Equal(["store/vectors.db"], KitFiles(Kit));
        Assert.Equal(Bytes(1), File.ReadAllBytes(Path.Combine(Kit, "store", "vectors.db")));
        Assert.False(File.Exists(_paths.DatabaseFile + ".before-restore"));
        Assert.False(Directory.Exists(Kit + ".before-restore"));
        Assert.False(File.Exists(Path.Combine(_root, "escape.txt")));
        Assert.False(File.Exists(Path.Combine(_paths.DataDirectory, "escape.txt")));
        Assert.False(File.Exists(Path.Combine(Path.GetPathRoot(_root)!, "escape.txt")));
        Assert.False(Directory.Exists(Path.Combine(_paths.DataDirectory, "restore-staging")));
        Assert.False(File.Exists(_paths.RestoreMarkerFile));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_restore_that_fails_after_the_first_move_puts_the_old_database_and_kit_back(bool databaseFails)
    {
        WriteKit("store/vectors.db", 1);
        SqliteConnection.ClearAllPools();
        // What SQLite had not yet written into the file goes aside with it, and comes back with it.
        File.WriteAllBytes(_paths.DatabaseFile + "-wal", Bytes(7));
        var database = File.ReadAllBytes(_paths.DatabaseFile);
        var newKit = Path.Combine(_root, "new-kit");
        var missing = Path.Combine(_root, "missing");
        if (databaseFails)
        {
            Directory.CreateDirectory(Path.Combine(newKit, "store"));
            File.WriteAllBytes(Path.Combine(newKit, "store", "vectors.db"), Bytes(2));
        }

        // Either the kit's folder went in and the database then cannot follow, or the kit cannot go in.
        Assert.ThrowsAny<IOException>(() => AdminStore.PutInPlace(
            _paths,
            () => File.Move(databaseFails ? missing : Path.Combine(_root, "copy.db"), _paths.DatabaseFile),
            databaseFails ? newKit : missing));

        Assert.Equal(database, File.ReadAllBytes(_paths.DatabaseFile));
        Assert.Equal(Bytes(7), File.ReadAllBytes(_paths.DatabaseFile + "-wal"));
        Assert.Equal(["store/vectors.db"], KitFiles(Kit));
        Assert.Equal(Bytes(1), File.ReadAllBytes(Path.Combine(Kit, "store", "vectors.db")));
        Assert.False(File.Exists(_paths.DatabaseFile + ".before-restore"));
        Assert.False(File.Exists(_paths.DatabaseFile + ".before-restore-wal"));
        Assert.False(Directory.Exists(Kit + ".before-restore"));
    }

    [Fact]
    public void A_placed_kit_folder_that_cannot_be_deleted_is_moved_aside_and_the_old_kit_comes_back()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "A read-only file cannot be deleted on Windows only.");
        WriteKit("store/vectors.db", 1);
        SqliteConnection.ClearAllPools();
        var database = File.ReadAllBytes(_paths.DatabaseFile);
        var newKit = Path.Combine(_root, "new-kit");
        Directory.CreateDirectory(Path.Combine(newKit, "store"));
        var stubborn = Path.Combine(newKit, "store", "vectors.db");
        File.WriteAllBytes(stubborn, Bytes(2));
        // Deleting the folder fails on this file; renaming the folder does not.
        File.SetAttributes(stubborn, FileAttributes.ReadOnly);
        try
        {
            var thrown = Assert.ThrowsAny<IOException>(() => AdminStore.PutInPlace(_paths, () => throw new IOException("The disk is full."), newKit));

            Assert.NotEqual(AdminStore.RestoreNotUndone, thrown.Message);
            Assert.Equal(database, File.ReadAllBytes(_paths.DatabaseFile));
            Assert.Equal(["store/vectors.db"], KitFiles(Kit));
            Assert.Equal(Bytes(1), File.ReadAllBytes(Path.Combine(Kit, "store", "vectors.db")));
            Assert.False(Directory.Exists(Kit + ".before-restore"));
        }
        finally
        {
            ClearReadOnly();
        }
    }

    [Fact]
    public void A_way_back_that_cannot_be_completed_says_so_and_keeps_the_old_kit()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "A folder holding an open file cannot be moved on Windows only.");
        WriteKit("store/vectors.db", 1);
        SqliteConnection.ClearAllPools();
        var database = File.ReadAllBytes(_paths.DatabaseFile);
        var newKit = Path.Combine(_root, "new-kit");
        Directory.CreateDirectory(Path.Combine(newKit, "store"));
        File.WriteAllBytes(Path.Combine(newKit, "store", "vectors.db"), Bytes(2));
        FileStream? held = null;
        try
        {
            var thrown = Assert.ThrowsAny<IOException>(() => AdminStore.PutInPlace(
                _paths,
                () =>
                {
                    // The kit's folder went in, and a program holds one of its files: it can be neither deleted nor moved.
                    held = new FileStream(Path.Combine(Kit, "store", "vectors.db"), FileMode.Open, FileAccess.Read, FileShare.None);
                    throw new IOException("The disk is full.");
                },
                newKit));

            Assert.Equal(AdminStore.RestoreNotUndone, thrown.Message);
            Assert.Equal(database, File.ReadAllBytes(_paths.DatabaseFile));
            // Nothing is lost: the old kit's folder waits beside it.
            Assert.Equal(Bytes(1), File.ReadAllBytes(Path.Combine(Kit + ".before-restore", "store", "vectors.db")));
        }
        finally
        {
            held?.Dispose();
        }
    }

    [Fact]
    public async Task What_a_backup_or_a_restore_left_is_removed_at_the_start_and_before_a_backup()
    {
        var leftovers = PlantLeftovers();

        Assert.False(AdminStore.ApplyPendingRestore(_paths));
        Assert.All(leftovers, path => Assert.False(Path.Exists(path), path));

        leftovers = PlantLeftovers();
        var backup = await _admin.BackUpAsync(Ct);

        Assert.All(leftovers, path => Assert.False(Path.Exists(path), path));
        Assert.True(File.Exists(Path.Combine(_paths.BackupDirectory, backup.Name)));
    }

    [Fact]
    public void Deleting_the_memories_asks_the_memory_service_to_forget_its_facts_before_the_rows_are_gone()
    {
        var memories = new MemoryRepository(_database, _time);
        memories.Add("general", "Deleted below.", MemoryOrigin.User);
        var settings = new SqliteSettingsStore(_database, _time, NullLogger<SqliteSettingsStore>.Instance);
        var admin = new AdminStore(_database, _paths, _time, settings, _pause);
        long? rowsWhenAsked = null;
        settings.Changed += (_, args) =>
        {
            if (args.Key == SettingKeys.MemoryProviderForgetFacts.Name)
            {
                rowsWhenAsked = _database.Number("SELECT count(*) FROM agent_memories;");
            }
        };

        Assert.Equal(1, admin.Delete("memories"));

        // Asked while the memory was still there: a stop between the two steps never keeps facts of deleted memories.
        Assert.Equal(1, rowsWhenAsked);
        Assert.True(settings.GetValue(SettingKeys.MemoryProviderForgetFacts));
        Assert.Equal(0, _database.Number("SELECT count(*) FROM agent_memories;"));
    }

    /// <summary>The staging folders and the unfinished zip a backup or a restore leaves when the app stops in its middle.</summary>
    private string[] PlantLeftovers()
    {
        Directory.CreateDirectory(_paths.BackupDirectory);
        string[] leftovers =
        [
            Path.Combine(_paths.DataDirectory, AdminStore.RestoreStagingFolder),
            Path.Combine(_paths.BackupDirectory, ".0123456789abcdef0123456789abcdef.staging"),
            Path.Combine(_paths.BackupDirectory, "trading-agent-20261101-120000.zip.partial"),
            Path.Combine(_paths.DataDirectory, AdminStore.RestoreFailedFolder),
        ];
        Directory.CreateDirectory(leftovers[0]);
        Directory.CreateDirectory(Path.Combine(leftovers[3], "store"));
        File.WriteAllBytes(Path.Combine(leftovers[3], "store", "vectors.db"), Bytes(6));
        File.WriteAllBytes(Path.Combine(leftovers[0], AdminStore.DatabaseEntry), Bytes(3));
        Directory.CreateDirectory(Path.Combine(leftovers[1], "memory-kit", "store"));
        File.WriteAllBytes(Path.Combine(leftovers[1], "memory-kit", "store", "vectors.db"), Bytes(4));
        File.WriteAllBytes(leftovers[2], Bytes(5));
        return leftovers;
    }

    /// <summary>Lets the test folder be removed: a read-only file would stop it.</summary>
    private void ClearReadOnly()
    {
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }
    }

    /// <summary>Distinct content for each number, a few kilobytes long.</summary>
    private static byte[] Bytes(int seed)
    {
        var bytes = new byte[4096 + seed];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static string[] KitFiles(string folder) =>
        [.. Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(folder, file).Replace('\\', '/'))
            .Order(StringComparer.Ordinal)];

    /// <summary>Rewrites the uncompressed size every entry declares in the zip's central directory.</summary>
    private static void DeclareSizes(string zip, uint size)
    {
        var bytes = File.ReadAllBytes(zip);
        for (var at = 0; at + 46 <= bytes.Length; at++)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at)) == 0x02014B50)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(at + 24), size);
            }
        }

        File.WriteAllBytes(zip, bytes);
    }

    private void WriteKit(string file, int seed)
    {
        var path = Path.Combine(Kit, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Bytes(seed));
    }

    /// <summary>The memory service as a backup sees it: it pauses, or does not in time, and goes on.</summary>
    private sealed class FakePause : IMemoryServicePause
    {
        public List<string> Calls { get; } = [];

        public bool Refuse { get; set; }

        public Action? OnPause { get; set; }

        public Action? OnResume { get; set; }

        public Task<IAsyncDisposable> PauseAsync(TimeSpan limit, CancellationToken cancellationToken)
        {
            Calls.Add("pause");
            Assert.Equal(AdminStore.MemoryServicePauseLimit, limit);
            if (Refuse)
            {
                throw new TimeoutException();
            }

            OnPause?.Invoke();
            return Task.FromResult<IAsyncDisposable>(new Handle(this));
        }

        private sealed class Handle(FakePause pause) : IAsyncDisposable
        {
            public ValueTask DisposeAsync()
            {
                pause.Calls.Add("resume");
                pause.OnResume?.Invoke();
                return ValueTask.CompletedTask;
            }
        }
    }
}
