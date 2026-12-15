using EmbedIO.Utilities;
using Microsoft.Data.Sqlite;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media.Imaging;
using SQLitePCL;
using Serilog;
using System.IO.Compression;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Channels;
using Windows.Storage;
using Windows.Storage.Streams;

namespace FluentDL.Services
{
    internal class DatabaseService
    {
        // Each queued write runs on the single consumer connection, in enqueue order.
        private static FluentDL.Core.Updates.AsyncPersistenceQueue<Func<SqliteConnection, Task>>? _writes;
        private static SqliteConnection? _consumerConnection;
        private static SqliteConnection Conn => _consumerConnection
            ?? throw new InvalidOperationException("Database not initialized. Call InitDatabase first.");
        public const string BackupFilePrefix = "backup_";
        private static string _applicationDataFolder = ApplicationData.Current.LocalFolder.Path;
        private static string _databaseFile = "fluentdl.db";
        private static string _dbPath = Path.Combine(_applicationDataFolder, _databaseFile);

        private static SqliteConnection CreateConnection()
        {
            var cs = new SqliteConnectionStringBuilder { DataSource = _dbPath }.ToString();
            var conn = new SqliteConnection(cs);
            return conn;
        }

        public static void StartConsumerTask()
        {
            _writes = new(write => write(Conn), error => Log.Error(error, "Queue persistence failed"));
        }

        private static FluentDL.Core.Updates.AsyncPersistenceQueue<Func<SqliteConnection, Task>> Writes =>
            _writes ?? throw new InvalidOperationException("Queue persistence is not initialized.");

        private static Task EnqueueAsync(Func<SqliteConnection, Task> write) => Writes.EnqueueAsync(() => Task.FromResult(write));

        public static async Task<string?> InitDatabase()
        {
            if (_consumerConnection != null) return null;

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_dbPath)!);

                var cs = new SqliteConnectionStringBuilder { DataSource = _dbPath }.ToString();
                _consumerConnection = new SqliteConnection(cs);
                await _consumerConnection.OpenAsync();

                using var cmd = _consumerConnection.CreateCommand();
                cmd.CommandText = @"
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                CREATE TABLE IF NOT EXISTS Items (
                    Hash TEXT PRIMARY KEY,
                    JsonText TEXT NOT NULL,
                    Image BLOB,
                    CreatedUtc TEXT NOT NULL
                );";
                await cmd.ExecuteNonQueryAsync();

                StartConsumerTask();
                Log.Information("Queue database initialized");
                return null;
            } catch (Exception ex)
            {
                if (_consumerConnection != null) await _consumerConnection.DisposeAsync();
                _consumerConnection = null;
                Log.Error(ex, "Queue database initialization failed");
                return $"Failed to initialize queue database: {ex.Message}";
            }
        }

        internal static async Task SaveForUpdateAsync(IReadOnlyList<(string Hash, string Json)> snapshot, CancellationToken token)
        {
            await Writes.FlushAsync(token);
            await EnqueueAsync(connection => QueueItemPersistence.SaveSnapshotAsync(connection, snapshot)).WaitAsync(token);
            await Writes.FlushAsync(token);
        }

        internal static Task ReplaceAlbumAsync(string hash, int position, int shift, IReadOnlyList<(string Hash, string Json)> tracks) =>
            EnqueueAsync(connection => QueueItemPersistence.ReplaceAlbumAsync(connection, hash, position, shift, tracks));

        internal static Task SaveMetadataAsync(string hash, string json) =>
            EnqueueAsync(connection => QueueItemPersistence.SaveMetadataAsync(connection, hash, json));

        internal static Task SaveArtworkAsync(string hash, string url, byte[]? bytes) =>
            EnqueueAsync(connection => QueueItemPersistence.SetArtworkAsync(connection, hash, url, bytes));

        internal static Task ReplaceTrackAsync(string? removedHash, string hash, string json) =>
            EnqueueAsync(connection => QueueItemPersistence.ReplaceAsync(connection, removedHash, hash, json));

        internal static Task ApplyQueueBatchAsync(IReadOnlyList<string> removedHashes, IReadOnlyList<(string Hash, string Json)> upserts) =>
            EnqueueAsync(connection => QueueItemPersistence.ApplyBatchAsync(connection, removedHashes, upserts));

        internal static Task FlushAsync() => Writes.FlushAsync();
        internal static Task FlushOnCloseAsync() => _writes?.FlushAsync() ?? Task.CompletedTask;

        internal static async Task<byte[]?> LoadArtworkByUrlAsync(string url)
        {
            await using var connection = CreateConnection();
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT Image FROM Items WHERE Image IS NOT NULL AND ({QueueItemPersistence.CoverExpression})=@u LIMIT 1";
            command.Parameters.AddWithValue("@u", url);
            return await command.ExecuteScalarAsync() as byte[];
        }

        public static async Task<Dictionary<string, string>> LoadQueueJSON()
        {
            var results = new Dictionary<string, string>();

            await using var conn = CreateConnection();
            await conn.OpenAsync();

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Hash, JsonText FROM Items";

            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                if (reader.IsDBNull(0)) continue;
                var hash = reader.GetString(0);
                var json = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
                results[hash] = json;
            }

            return results;
        }

        public static async Task<InMemoryRandomAccessStream?> LoadImageStreamAsync(string hash)
        {
            if (string.IsNullOrWhiteSpace(hash)) return null;

            try
            {
                await using var conn = CreateConnection();
                await conn.OpenAsync();

                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT Image FROM Items WHERE Hash = @h LIMIT 1;";
                cmd.Parameters.AddWithValue("@h", hash);

                // Using ExecuteScalar or a Reader is fine for small/medium blobs
                var data = await cmd.ExecuteScalarAsync();
                if (data is byte[] bytes)
                {
                    var ms = new InMemoryRandomAccessStream();
                    await ms.WriteAsync(bytes.AsBuffer());
                    ms.Seek(0);
                    return ms;
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Cached queue image could not be read");
            }
            return null;
        }

        public static async Task<BitmapImage?> GetBitmapAsync(string hash, DispatcherQueue dispatcher, int decodeHeight = 76)
        {
            try
            {
                var stream = await LoadImageStreamAsync(hash);
                if (stream == null) return null;

                TaskCompletionSource<BitmapImage?> tcs = new();

                bool success = dispatcher.TryEnqueue(async () =>
                {
                    try
                    {
                        var bitmap = new BitmapImage();
                        if (decodeHeight > 0) bitmap.DecodePixelHeight = decodeHeight;

                        await bitmap.SetSourceAsync(stream);
                        tcs.SetResult(bitmap);
                    }
                    catch (Exception ex)
                    {
                        Log.Warning(ex, "Cached queue image could not be decoded");
                        tcs.SetResult(null);
                    }
                    finally
                    {
                        // Ensure the stream is cleaned up after the bitmap is done with it
                        stream.Dispose();
                    }
                });

                if (!success) return null; // Dispatcher is shutting down

                return await tcs.Task;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Cached queue image could not be loaded");
                return null;
            }
        }

        public static async Task Clear()
        {
            try
            {
                await EnqueueAsync(QueueItemPersistence.ClearAsync);
                Log.Information("Persisted queue cleared");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Persisted queue could not be cleared");
            }
        }

        public static async Task Remove(string hash)
        {
            if (hash == null) return;

            try
            {
                await EnqueueAsync(connection => QueueItemPersistence.RemoveAsync(connection, hash));
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Queue item could not be removed from storage");
            }
        }

        internal static async Task RemoveManyAsync(IReadOnlyList<string> hashes)
        {
            if (hashes.Count == 0) return;
            await EnqueueAsync(connection => QueueItemPersistence.RemoveManyAsync(connection, hashes));
        }

        public static List<FileInfo> GetBackups()
        {
            var backupsDir = Path.Combine(_applicationDataFolder, "Backups");
            if (!Directory.Exists(backupsDir)) return [];
            return new DirectoryInfo(backupsDir)
                    .GetFiles($"{BackupFilePrefix}*.zip")
                    .OrderByDescending(f => f.Name)
                    .ToList();
        }

        public static async Task CreateBackup(int keep = 5)
        {
            var backupsDir = Path.Combine(_applicationDataFolder, "Backups");
            Directory.CreateDirectory(backupsDir);
            var ts = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss");
            var zip = Path.Combine(backupsDir, $"{BackupFilePrefix}{ts}.zip");
            await CreateBackupAtPathAsync(_dbPath, zip, _writes != null ? () => _writes.DrainAsync() : null);

            // Rotate keep latest `keep` zip files
            var files = GetBackups();
            foreach (var f in files.Skip(keep)) f.Delete();
        }

        public static Task CreateBackupAtPath(string zipPath) =>
            CreateBackupAtPathAsync(_dbPath, zipPath, _writes != null ? () => _writes.DrainAsync() : null);

        internal static async Task CreateBackupAtPathAsync(string sourceDbPath, string zipPath, Func<Task>? drainWritesAsync = null)
        {
            if (string.IsNullOrWhiteSpace(zipPath)) throw new ArgumentException("zipPath required", nameof(zipPath));
            if (drainWritesAsync != null) await drainWritesAsync();

            var directory = Path.GetDirectoryName(zipPath);
            if (string.IsNullOrWhiteSpace(directory)) throw new ArgumentException("zipPath must include a directory", nameof(zipPath));

            Directory.CreateDirectory(directory);
            var entryName = $"{Path.GetFileNameWithoutExtension(zipPath)}.db";
            var tempSnapshot = Path.Combine(Path.GetTempPath(), $"fluentdl-backup-{Guid.NewGuid():N}.db");
            try
            {
                // Create safe snapshot in an isolated temp file so destination .db files are never overwritten or deleted.
                var sourceConnStr = new SqliteConnectionStringBuilder { DataSource = sourceDbPath }.ToString();
                var destConnStr = new SqliteConnectionStringBuilder { DataSource = tempSnapshot }.ToString();
                using (var src = new SqliteConnection(sourceConnStr))
                using (var dst = new SqliteConnection(destConnStr))
                {
                    await src.OpenAsync();
                    using (var cmd = src.CreateCommand())
                    {
                        cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                        await cmd.ExecuteScalarAsync();
                    }

                    await dst.OpenAsync();
                    await Task.Run(() => src.BackupDatabase(dst));
                    await dst.CloseAsync();
                    await src.CloseAsync();
                }

                SqliteConnection.ClearAllPools();

                // Compress (Zip)
                using (var zipFs = new FileStream(zipPath, FileMode.Create))
                using (var archive = new ZipArchive(zipFs, ZipArchiveMode.Create))
                {
                    var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
                    using var entryStream = entry.Open();
                    using var fileStream = File.OpenRead(tempSnapshot);
                    await fileStream.CopyToAsync(entryStream);
                }
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                try { if (File.Exists(tempSnapshot)) File.Delete(tempSnapshot); }
                catch (Exception ex) { Log.Warning(ex, "Could not delete temporary backup snapshot {SnapshotPath}", tempSnapshot); }
            }
        }

        private static async Task VerifyBackupSchemaAsync(SqliteConnection check)
        {
            using (var schema = check.CreateCommand())
            {
                schema.CommandText = "SELECT Hash, JsonText, Image, CreatedUtc FROM Items LIMIT 1;";
                await using var reader = await schema.ExecuteReaderAsync();
            }

            // Let SQLite's own compiler verify the exact ON CONFLICT(Hash COLLATE BINARY) upsert plan
            // (case-sensitive BINARY unique/PK on Hash, non-partial, non-expression, non-view).
            using (var explain = check.CreateCommand())
            {
                explain.CommandText = "EXPLAIN INSERT INTO Items (Hash, JsonText, Image, CreatedUtc) VALUES (@h, @j, @b, @t) "
                    + "ON CONFLICT(Hash COLLATE BINARY) DO UPDATE SET JsonText=excluded.JsonText, Image=excluded.Image;";
                await using var reader = await explain.ExecuteReaderAsync();
            }

            var knownColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Hash", "JsonText", "Image", "CreatedUtc" };
            var pkColumns = new List<(string Name, string Type)>();
            using (var tableInfo = check.CreateCommand())
            {
                tableInfo.CommandText = "PRAGMA table_info(Items);";
                await using var reader = await tableInfo.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    var colName = reader.GetString(1);
                    var colType = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
                    var notNull = reader.GetInt32(3) != 0;
                    var hasDefault = !reader.IsDBNull(4);
                    var pk = reader.GetInt32(5);
                    if (pk > 0) pkColumns.Add((colName, colType));
                    if (!knownColumns.Contains(colName) && notNull && !hasDefault)
                        throw new InvalidOperationException($"Backup Items table has unsupported required column '{colName}'.");
                }
            }

            if (pkColumns.Count == 1
                && string.Equals(pkColumns[0].Name, "Hash", StringComparison.OrdinalIgnoreCase)
                && string.Equals(pkColumns[0].Type.Trim(), "INTEGER", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Backup Items.Hash column cannot be INTEGER PRIMARY KEY.");
            }
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Could not delete temporary file {FilePath}", path);
            }
        }

        internal static async Task<string> ExtractAndValidateBackupAsync(string zipPath, string targetDirectory)
        {
            Directory.CreateDirectory(targetDirectory);
            // Stage on the same volume as the target DB so Windows File.Replace never fails with cross-volume IOException.
            var temp = Path.Combine(targetDirectory, $".fluentdl-restore-{Guid.NewGuid():N}.tmp");
            try
            {
                // 1. Extract the database entry to a temp file, skipping directory entries and preferring .db files
                using (var archive = ZipFile.OpenRead(zipPath))
                {
                    var entry = archive.Entries.FirstOrDefault(e =>
                        !string.IsNullOrEmpty(e.Name) && e.Name.EndsWith(".db", StringComparison.OrdinalIgnoreCase))
                        ?? archive.Entries.FirstOrDefault(e => !string.IsNullOrEmpty(e.Name));
                    if (entry == null) throw new InvalidOperationException("Zip contains no database file");

                    using (var entryStream = entry.Open())
                    using (var outFs = File.Open(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        await entryStream.CopyToAsync(outFs);
                    }
                }

                // 2. Verify SQLite integrity, required Items columns, and ON CONFLICT(Hash) upsert compatibility before touching the live DB
                var checkConnStr = new SqliteConnectionStringBuilder { DataSource = temp }.ToString();
                using (var check = new SqliteConnection(checkConnStr))
                {
                    await check.OpenAsync();
                    using (var cmd = check.CreateCommand())
                    {
                        cmd.CommandText = "PRAGMA integrity_check;";
                        var result = await cmd.ExecuteScalarAsync();
                        if (result?.ToString() != "ok") throw new InvalidOperationException("Backup integrity check failed: " + result);
                    }
                    await VerifyBackupSchemaAsync(check);
                    await check.CloseAsync();
                }

                // Release any pooled connections to the temp file before replacing
                SqliteConnection.ClearAllPools();
                return temp;
            }
            catch
            {
                SqliteConnection.ClearAllPools();
                TryDeleteFile(temp);
                throw;
            }
        }

        private static void ReplaceDatabaseFile(string tempPath, string targetDbPath)
        {
            SqliteConnection.ClearAllPools();
            var backupOld = targetDbPath + ".bak";
            var hadTarget = File.Exists(targetDbPath);
            if (hadTarget)
                File.Replace(tempPath, targetDbPath, backupOld, ignoreMetadataErrors: true);
            else
                File.Move(tempPath, targetDbPath);

            try
            {
                // Always remove stale WAL/SHM sidecars immediately after swapping so old WAL frames cannot replay onto the restored DB.
                var wal = targetDbPath + "-wal";
                var shm = targetDbPath + "-shm";
                if (File.Exists(wal)) File.Delete(wal);
                if (File.Exists(shm)) File.Delete(shm);
            }
            catch
            {
                if (hadTarget && File.Exists(backupOld))
                {
                    try { File.Move(backupOld, targetDbPath, overwrite: true); }
                    catch (Exception rollbackEx) { Log.Error(rollbackEx, "Could not roll back live database after sidecar cleanup failed"); }
                }
                throw;
            }

            TryDeleteFile(backupOld);
        }

        public static async Task RestoreFromZip(string zipPath, string targetDbPath)
        {
            var targetDirectory = Path.GetDirectoryName(Path.GetFullPath(targetDbPath))
                ?? throw new ArgumentException("targetDbPath must include a directory", nameof(targetDbPath));
            var temp = await ExtractAndValidateBackupAsync(zipPath, targetDirectory);
            try
            {
                ReplaceDatabaseFile(temp, targetDbPath);
            }
            catch
            {
                SqliteConnection.ClearAllPools();
                TryDeleteFile(temp);
                throw;
            }
        }

        public static async Task RestoreZip(string zipPath, Func<Task>? beforeSwapAsync = null, Action? onStorageReplaced = null)
        {
            // Validate the backup completely before stopping artwork workers, persistence, or closing the live connection.
            var targetDirectory = Path.GetDirectoryName(Path.GetFullPath(_dbPath))!;
            var temp = await ExtractAndValidateBackupAsync(zipPath, targetDirectory);
            var primaryFailed = false;
            try
            {
                if (beforeSwapAsync != null) await beforeSwapAsync();

                SqliteConnection.ClearAllPools();

                // Wait for queued writes to finish and detach _writes before closing the consumer connection
                var writes = _writes;
                _writes = null;
                if (writes != null)
                {
                    await writes.CompleteAsync();
                }

                // Detach _consumerConnection before closing so InitDatabase() in finally always reopens both connection and queue
                var conn = _consumerConnection;
                _consumerConnection = null;
                if (conn != null)
                {
                    try
                    {
                        using var checkpoint = conn.CreateCommand();
                        checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                        await checkpoint.ExecuteScalarAsync();
                    }
                    catch (Exception ex)
                    {
                        Log.Warning(ex, "Pre-restore WAL checkpoint failed; proceeding with backup swap");
                    }
                    await conn.CloseAsync();
                    await conn.DisposeAsync();
                }

                ReplaceDatabaseFile(temp, _dbPath);
                onStorageReplaced?.Invoke();
            }
            catch
            {
                primaryFailed = true;
                SqliteConnection.ClearAllPools();
                TryDeleteFile(temp);
                throw;
            }
            finally
            {
                // Reopen global consumer connection and surface initialization failure if no primary error occurred
                var initError = await InitDatabase();
                if (!primaryFailed && initError != null)
                    throw new IOException(initError);
            }
        }
    }
}
