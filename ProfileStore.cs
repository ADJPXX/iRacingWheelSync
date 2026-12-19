using System.Security.Cryptography;

namespace iRacingWheelSync;

internal sealed class ProfileStore(string directory)
{
    private const string JournalName = ".iRacingWheelSync.pending";
    private const string JournalHeader = "iRacingWheelSync/profile/1";
    internal const int MaxYamlBytes = 4 * 1024 * 1024;
    internal const int MaxControlsBytes = 32 * 1024 * 1024;
    private readonly string journalPath = Path.Combine(directory, JournalName);

    // Called after the YAML has reached disk, also when finishing a pending transaction.
    internal Action? AfterYamlFlush { private get; init; }
    internal Action<FileStream> FlushProfile { private get; init; } = stream => stream.Flush(flushToDisk: true);

    internal SyncResult Synchronize(Func<byte[], byte[], MigrationPlan> plan, Func<bool> isRunning,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(isRunning);
        token.ThrowIfCancellationRequested();
        if (isRunning()) return SyncResult.Running;

        FileStream? yaml = null;
        FileStream? controls = null;
        try
        {
            try
            {
                yaml = OpenProfileFile(Path.Combine(directory, "joyCalib.yaml"));
                controls = OpenProfileFile(Path.Combine(directory, "controls.cfg"));
            }
            catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return SyncResult.MissingFiles;
            }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33)
            {
                return SyncResult.Busy;
            }

            // Both paths stay exclusively open, including during planning, flush and rollback.
            // A stale .tmp predates the commit decision and has never authorized any writes.
            var staging = journalPath + ".tmp";
            if (File.Exists(staging)) File.Delete(staging);
            var change = ReadJournal();
            var recovering = change != null;
            var currentYaml = ReadAll(yaml, MaxYamlBytes);
            var currentControls = ReadAll(controls, MaxControlsBytes);
            if (change != null)
            {
                if (!Compatible(currentYaml, change.OldYaml, change.NewYaml) ||
                    !Compatible(currentControls, change.OldControls, change.NewControls))
                    throw new InvalidDataException($"External profile edit conflicts with {journalPath}. The files and journal were preserved.");
            }
            else
            {
                var migration = plan(currentYaml, currentControls);
                if (migration.Result != SyncResult.Updated) return migration.Result;
                ArgumentNullException.ThrowIfNull(migration.Yaml);
                ArgumentNullException.ThrowIfNull(migration.Controls);
                // The planner owns its arrays and can edit them in place. Read the originals
                // again through the same locked handles before putting them in the journal.
                CheckSize(migration.Yaml.Length, MaxYamlBytes, yaml.Name);
                CheckSize(migration.Controls.Length, MaxControlsBytes, controls.Name);
                currentYaml = ReadAll(yaml, MaxYamlBytes);
                currentControls = ReadAll(controls, MaxControlsBytes);
                change = new Change(currentYaml, currentControls, migration.Yaml, migration.Controls);
                EnsureWritable(yaml, controls, change);
                token.ThrowIfCancellationRequested();
                if (isRunning()) return SyncResult.Running;
                WriteJournal(change, staging);
            }

            EnsureWritable(yaml, controls, change);
            bool running;
            try
            {
                running = isRunning();
                token.ThrowIfCancellationRequested();
            }
            catch
            {
                if (!recovering) File.Delete(journalPath);
                throw;
            }
            if (running)
            {
                if (!recovering) File.Delete(journalPath);
                return SyncResult.Running;
            }
            // Beyond the first write the pair must be finished even if shutdown is requested.
            try
            {
                WriteIfChanged(yaml, currentYaml, change.NewYaml);
                AfterYamlFlush?.Invoke();
                WriteIfChanged(controls, currentControls, change.NewControls);
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                try
                {
                    WriteIfChanged(yaml, ReadAll(yaml, MaxYamlBytes), change.OldYaml);
                    WriteIfChanged(controls, ReadAll(controls, MaxControlsBytes), change.OldControls);
                    File.Delete(journalPath);
                }
                catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException)
                {
                    throw new IOException($"Update and rollback failed. Recovery journal: {journalPath}.",
                        new AggregateException(failure, rollback));
                }
                throw;
            }
            File.Delete(journalPath);
            return SyncResult.Updated;
        }
        finally
        {
            try { controls?.Dispose(); }
            finally { yaml?.Dispose(); }
        }
    }

    private static FileStream OpenProfileFile(string path)
    {
        try { return new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, bufferSize: 1); }
        catch (UnauthorizedAccessException)
        {
            // A read-only, already synchronized profile can still be inspected.
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        }
    }

    private static void CheckSize(long length, int limit, string name)
    {
        if (length < 0 || length > limit)
            throw new InvalidDataException($"Invalid {name} size ({length} bytes). Limit: {limit} bytes.");
    }

    private static byte[] ReadAll(FileStream stream, int limit)
    {
        CheckSize(stream.Length, limit, stream.Name);
        stream.Position = 0;
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static void EnsureWritable(FileStream yaml, FileStream controls, Change change)
    {
        // A previous owner may have written the target to the OS cache and died before flushing.
        if (!yaml.CanWrite && !change.OldYaml.AsSpan().SequenceEqual(change.NewYaml))
            throw new UnauthorizedAccessException($"Read-only profile file: {yaml.Name}.");
        if (!controls.CanWrite && !change.OldControls.AsSpan().SequenceEqual(change.NewControls))
            throw new UnauthorizedAccessException($"Read-only profile file: {controls.Name}.");
    }

    private void WriteIfChanged(FileStream stream, byte[] current, byte[] desired)
    {
        if (!current.AsSpan().SequenceEqual(desired))
        {
            stream.Position = 0;
            stream.Write(desired);
            if (stream.Length != desired.Length) stream.SetLength(desired.Length);
        }
        // A read-back can come from the OS cache. Replay and rollback need their own
        // successful durability barriers before they are allowed to retire the journal.
        if (stream.CanWrite) FlushProfile(stream);
    }

    private static bool Compatible(byte[] current, byte[] oldBytes, byte[] newBytes)
    {
        if (current.AsSpan().SequenceEqual(oldBytes) || current.AsSpan().SequenceEqual(newBytes)) return true;
        return MatchesPartialWrite(current, oldBytes, newBytes) || MatchesPartialWrite(current, newBytes, oldBytes);
    }

    private static bool MatchesPartialWrite(byte[] current, byte[] oldBytes, byte[] newBytes)
    {
        // Both an update and its rollback overwrite from offset zero, then truncate.
        if (current.Length < oldBytes.Length || current.Length > Math.Max(oldBytes.Length, newBytes.Length))
            return false;
        var prefixLength = current.AsSpan(0, Math.Min(current.Length, newBytes.Length)).CommonPrefixLength(newBytes);
        if (prefixLength == current.Length) return true;
        return current.Length == oldBytes.Length &&
            current.AsSpan(prefixLength).SequenceEqual(oldBytes.AsSpan(prefixLength));
    }

    private sealed record Change(byte[] OldYaml, byte[] OldControls, byte[] NewYaml, byte[] NewControls);

    private void WriteJournal(Change change, string staging)
    {
        try
        {
            using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(JournalHeader.ToCharArray());
                foreach (var value in new[] { change.OldYaml, change.OldControls, change.NewYaml, change.NewControls })
                {
                    writer.Write(value.Length);
                    writer.Write(SHA256.HashData(value));
                    writer.Write(value);
                }
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }
            File.Move(staging, journalPath);
        }
        finally
        {
            if (File.Exists(staging)) File.Delete(staging);
        }
    }

    private Change? ReadJournal()
    {
        FileStream stream;
        try { stream = new FileStream(journalPath, FileMode.Open, FileAccess.Read, FileShare.Read); }
        catch (FileNotFoundException) { return null; }
        using (stream)
        using (var reader = new BinaryReader(stream))
        {
            if (new string(reader.ReadChars(JournalHeader.Length)) != JournalHeader)
                throw new InvalidDataException($"Invalid recovery journal header: {journalPath}.");
            var change = new Change(ReadEntry(reader, MaxYamlBytes), ReadEntry(reader, MaxControlsBytes),
                ReadEntry(reader, MaxYamlBytes), ReadEntry(reader, MaxControlsBytes));
            if (stream.Position != stream.Length) throw new InvalidDataException("Extra recovery journal data.");
            return change;
        }
    }

    private static byte[] ReadEntry(BinaryReader reader, int limit)
    {
        var length = reader.ReadInt32();
        var digest = reader.ReadBytes(SHA256.HashSizeInBytes);
        CheckSize(length, limit, "journal entry");
        if (length > reader.BaseStream.Length - reader.BaseStream.Position)
            throw new InvalidDataException("Invalid recovery journal entry length.");
        var bytes = reader.ReadBytes(length);
        if (!SHA256.HashData(bytes).AsSpan().SequenceEqual(digest))
            throw new InvalidDataException("Damaged recovery journal entry.");
        return bytes;
    }
}
