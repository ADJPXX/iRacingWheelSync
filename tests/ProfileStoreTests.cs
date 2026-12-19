namespace iRacingWheelSync.Tests;

public sealed class ProfileStoreTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("wheel-profile-").FullName;
    private string Yaml => Path.Combine(directory, "joyCalib.yaml");
    private string Controls => Path.Combine(directory, "controls.cfg");
    private string Journal => Path.Combine(directory, ".iRacingWheelSync.pending");
    private static readonly byte[] OldYaml = [1, 2, 3, 4];
    private static readonly byte[] OldControls = [5, 6, 7, 8];
    private static readonly byte[] NewYaml = [11, 12, 13, 14];
    private static readonly byte[] NewControls = [15, 16, 17, 18];

    public ProfileStoreTests()
    {
        File.WriteAllBytes(Yaml, OldYaml);
        File.WriteAllBytes(Controls, OldControls);
    }

    public void Dispose()
    {
        if (File.Exists(Controls)) File.SetAttributes(Controls, FileAttributes.Normal);
        Directory.Delete(directory, recursive: true);
    }

    private static MigrationPlan Update(byte[] yaml, byte[] controls) =>
        new(SyncResult.Updated, NewYaml, NewControls);

    private static MigrationPlan UnexpectedPlan(byte[] yaml, byte[] controls) =>
        throw new InvalidOperationException("The planner should not have been called.");

    private SyncResult Run(ProfileStore? store = null, Func<byte[], byte[], MigrationPlan>? plan = null,
        Func<bool>? running = null, CancellationToken token = default) =>
        (store ?? new ProfileStore(directory)).Synchronize(plan ?? Update, running ?? (() => false), token);

    private void AssertFiles(byte[] yaml, byte[] controls)
    {
        Assert.Equal(yaml, File.ReadAllBytes(Yaml));
        Assert.Equal(controls, File.ReadAllBytes(Controls));
    }

    private sealed class AbruptStop : Exception { }

    private void StopBetweenFiles()
    {
        // Only the normal IO-error handler rolls back. This exception unwinds the handles
        // without finishing the transaction, like reopening the profile after process loss.
        var store = new ProfileStore(directory) { AfterYamlFlush = () => throw new AbruptStop() };
        Assert.Throws<AbruptStop>(() => Run(store));
        AssertFiles(NewYaml, OldControls);
        Assert.True(File.Exists(Journal));
    }

    [Fact]
    public void LockedSecondFileLeavesBothFilesUntouchedAndReleasesFirstHandle()
    {
        using (File.Open(Controls, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal(SyncResult.Busy, Run(plan: UnexpectedPlan));
        AssertFiles(OldYaml, OldControls);
        Assert.False(File.Exists(Journal));
        Assert.Equal(SyncResult.Updated, Run());
    }

    [Fact]
    public void MissingSecondFileIsRetryableAndReleasesFirstHandle()
    {
        File.Delete(Controls);
        Assert.Equal(SyncResult.MissingFiles, Run(plan: UnexpectedPlan));
        Assert.Equal(OldYaml, File.ReadAllBytes(Yaml));
        File.WriteAllBytes(Controls, OldControls);
        Assert.Equal(SyncResult.Updated, Run());
    }

    [Fact]
    public async Task SharingViolationsSerializeCompetingInstancesWhilePlannerIsBlocked()
    {
        using var planned = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var owner = Task.Factory.StartNew(() => Run(plan: (yaml, controls) =>
        {
            planned.Set();
            if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
            return Update(yaml, controls);
        }), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            Assert.True(planned.Wait(TimeSpan.FromSeconds(10)));
            Parallel.For(0, 48, _ =>
                Assert.Equal(SyncResult.Busy, Run(plan: UnexpectedPlan)));
            Assert.Throws<IOException>(() => File.WriteAllBytes(Yaml, [99]));
            Assert.Throws<IOException>(() => File.WriteAllBytes(Controls, [99]));
        }
        finally { release.Set(); }
        Assert.Equal(SyncResult.Updated, await owner.WaitAsync(TimeSpan.FromSeconds(10)));
        AssertFiles(NewYaml, NewControls);
        Assert.False(File.Exists(Journal));
    }

    [Fact]
    public void ProcessStartingDuringPlanningPreventsBothWrites()
    {
        bool running = false;
        Assert.Equal(SyncResult.Running, Run(plan: (y, c) =>
        {
            running = true;
            return Update(y, c);
        }, running: () => running));
        AssertFiles(OldYaml, OldControls);
        Assert.False(File.Exists(Journal));
    }

    [Fact]
    public void AlreadyRunningSkipsAllProfileAccess()
    {
        File.Delete(Controls);
        Assert.Equal(SyncResult.Running, Run(plan: UnexpectedPlan, running: () => true));
        Assert.Equal(OldYaml, File.ReadAllBytes(Yaml));
    }

    [Fact]
    public void CancellationDuringPlanningAndBeforeEntryLeaveNoTransaction()
    {
        using var cancel = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => Run(plan: (y, c) =>
        {
            cancel.Cancel();
            return Update(y, c);
        }, token: cancel.Token));
        Assert.Throws<OperationCanceledException>(() => Run(plan: UnexpectedPlan, token: cancel.Token));
        AssertFiles(OldYaml, OldControls);
        Assert.False(File.Exists(Journal));
    }

    [Fact]
    public void CancellationAfterFirstFlushCompletesBothFiles()
    {
        using var cancel = new CancellationTokenSource();
        var store = new ProfileStore(directory) { AfterYamlFlush = cancel.Cancel };
        Assert.Equal(SyncResult.Updated, Run(store, token: cancel.Token));
        AssertFiles(NewYaml, NewControls);
        Assert.False(File.Exists(Journal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NewJournalIsWithdrawnWhenCommitGateCloses(bool cancelAtGate)
    {
        using var cancel = new CancellationTokenSource();
        bool Probe()
        {
            if (!File.Exists(Journal)) return false;
            if (cancelAtGate) cancel.Cancel();
            return true;
        }
        if (cancelAtGate)
            Assert.Throws<OperationCanceledException>(() => Run(running: Probe, token: cancel.Token));
        else
            Assert.Equal(SyncResult.Running, Run(running: Probe));
        AssertFiles(OldYaml, OldControls);
        Assert.False(File.Exists(Journal));
    }

    [Fact]
    public void IoErrorAfterFirstWriteRollsBackImmediatelyEvenWhenPlannerMutatesInputs()
    {
        var store = new ProfileStore(directory) { AfterYamlFlush = () => throw new IOException("Disk failure") };
        Assert.Throws<IOException>(() => Run(store, (y, c) =>
        {
            NewYaml.CopyTo(y, 0);
            NewControls.CopyTo(c, 0);
            return new MigrationPlan(SyncResult.Updated, y, c);
        }));
        AssertFiles(OldYaml, OldControls);
        Assert.False(File.Exists(Journal));
        Assert.Equal(SyncResult.Updated, Run());
    }

    [Fact]
    public void RollbackKeepsJournalIfDurabilityBarrierFailsEvenForMatchingBytes()
    {
        var flushes = new List<string>();
        var store = new ProfileStore(directory)
        {
            FlushProfile = file =>
            {
                flushes.Add(Path.GetFileName(file.Name));
                if (flushes.Count is 1 or 3) throw new IOException("Flush failed");
                file.Flush(flushToDisk: true);
            }
        };
        Assert.Throws<IOException>(() => Run(store));
        Assert.Equal(new[] { "joyCalib.yaml", "joyCalib.yaml", "controls.cfg" }, flushes);
        AssertFiles(OldYaml, OldControls);
        Assert.True(File.Exists(Journal));
        Assert.Equal(SyncResult.Updated, Run(plan: UnexpectedPlan));
        AssertFiles(NewYaml, NewControls);
    }

    [Fact]
    public void LockedJournalAfterCommitRequiresFreshFlushOfBothMatchingFilesOnReplay()
    {
        FileStream? journalReader = null;
        var store = new ProfileStore(directory) { AfterYamlFlush = () => journalReader = File.OpenRead(Journal) };
        try { Assert.Throws<IOException>(() => Run(store)); }
        finally { journalReader?.Dispose(); }
        AssertFiles(NewYaml, NewControls);
        Assert.True(File.Exists(Journal));

        File.SetAttributes(Controls, FileAttributes.ReadOnly);
        Assert.Throws<UnauthorizedAccessException>(() => Run(plan: UnexpectedPlan));
        Assert.True(File.Exists(Journal));
        File.SetAttributes(Controls, FileAttributes.Normal);
        var flushes = new List<string>();
        var next = new ProfileStore(directory)
        {
            FlushProfile = file =>
            {
                flushes.Add(Path.GetFileName(file.Name));
                file.Flush(flushToDisk: true);
            }
        };
        Assert.Equal(SyncResult.Updated, Run(next, UnexpectedPlan));
        Assert.Equal(new[] { "joyCalib.yaml", "controls.cfg" }, flushes);
        AssertFiles(NewYaml, NewControls);
        Assert.False(File.Exists(Journal));
    }

    [Fact]
    public void FreshInstanceCompletesInterruptedPairUsingJournalBeforePlanning()
    {
        StopBetweenFiles();
        Assert.Equal(SyncResult.Running, Run(plan: UnexpectedPlan, running: () => true));
        AssertFiles(NewYaml, OldControls);
        Assert.Equal(SyncResult.Updated, Run(plan: UnexpectedPlan));
        AssertFiles(NewYaml, NewControls);
        Assert.False(File.Exists(Journal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InterruptedWriteOrRollbackWithMixedPrefixIsRecovered(bool rollback)
    {
        StopBetweenFiles();
        File.WriteAllBytes(Controls, rollback
            ? [OldControls[0], OldControls[1], NewControls[2], NewControls[3]]
            : [NewControls[0], NewControls[1], OldControls[2], OldControls[3]]);
        Assert.Equal(SyncResult.Updated, Run(plan: UnexpectedPlan));
        AssertFiles(NewYaml, NewControls);
    }

    [Fact]
    public void ExternalEditAfterCrashIsPreservedAndJournalRetained()
    {
        StopBetweenFiles();
        byte[] external = [51, 52, 53, 54];
        File.WriteAllBytes(Controls, external);
        Assert.Throws<InvalidDataException>(() => Run(plan: UnexpectedPlan));
        AssertFiles(NewYaml, external);
        Assert.True(File.Exists(Journal));
    }

    [Fact]
    public void DamagedJournalNeverAuthorizesAWrite()
    {
        StopBetweenFiles();
        var journal = File.ReadAllBytes(Journal);
        journal[^1] ^= 1;
        File.WriteAllBytes(Journal, journal);
        Assert.Throws<InvalidDataException>(() => Run(plan: UnexpectedPlan));
        AssertFiles(NewYaml, OldControls);
        Assert.Equal(journal, File.ReadAllBytes(Journal));
    }

    [Fact]
    public void IncompleteJournalStagingCanBeRecoveredWithoutTouchingProfiles()
    {
        File.WriteAllBytes(Journal + ".tmp", [1, 2]);
        Assert.Equal(SyncResult.Equal, Run(plan: (_, _) => new MigrationPlan(SyncResult.Equal)));
        AssertFiles(OldYaml, OldControls);
        Assert.False(File.Exists(Journal + ".tmp"));
        Assert.False(File.Exists(Journal));
    }

    [Fact]
    public void ReadOnlyFileAllowsInspectionAndPreventsPartialMigration()
    {
        File.SetAttributes(Controls, FileAttributes.ReadOnly);
        Assert.Equal(SyncResult.Equal, Run(plan: (_, _) => new MigrationPlan(SyncResult.Equal)));
        Assert.Throws<UnauthorizedAccessException>(() => Run());
        AssertFiles(OldYaml, OldControls);
        Assert.False(File.Exists(Journal));
    }

    [Theory]
    [InlineData(true, ProfileStore.MaxYamlBytes)]
    [InlineData(false, ProfileStore.MaxControlsBytes)]
    public void OversizedProfileIsRefusedBeforePlanning(bool yaml, int limit)
    {
        using (var file = File.OpenWrite(yaml ? Yaml : Controls))
            file.SetLength((long)limit + 1);
        Assert.Throws<InvalidDataException>(() => Run(plan: UnexpectedPlan));
        Assert.Equal((long)limit + 1, new FileInfo(yaml ? Yaml : Controls).Length);
        Assert.False(File.Exists(Journal));
    }

    [Theory]
    [InlineData(0, ProfileStore.MaxYamlBytes + 1)]
    [InlineData(1, ProfileStore.MaxControlsBytes + 1)]
    [InlineData(2, -1)]
    public void JournalEntryWithImpossibleLengthIsRefused(int entry, int length)
    {
        StopBetweenFiles();
        using (var stream = File.Open(Journal, FileMode.Open, FileAccess.ReadWrite))
        using (var writer = new BinaryWriter(stream))
        {
            stream.Position = "iRacingWheelSync/profile/1".Length;
            // This fixture uses four data bytes per entry, plus length and SHA-256.
            stream.Position += entry * (sizeof(int) + 32 + 4);
            writer.Write(length);
        }
        Assert.Throws<InvalidDataException>(() => Run(plan: UnexpectedPlan));
        AssertFiles(NewYaml, OldControls);
        Assert.True(File.Exists(Journal));
    }
}
