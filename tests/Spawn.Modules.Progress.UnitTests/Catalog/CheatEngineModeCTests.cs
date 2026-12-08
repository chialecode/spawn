using System.Text;
using Spawn.Contracts;
using Spawn.Core;
using Spawn.Modules.Progress.Catalog;
using Spawn.Modules.Progress.Runtime;
using Xunit;

namespace Spawn.Modules.Progress.UnitTests.Catalog;

/// <summary>
/// Comprehensive offline unit tests for Issue #120 (T3):
/// official Cheat Engine Mode C detection/validation, first-class <c>.ct</c>/<c>.cetrainer</c> local import,
/// XXE/DTD/Zip-Slip/size-cap/TOCTOU defenses, companion readme extraction, pre-trainer snapshot,
/// anti-cheat safety gate enforcement, FLiNG A0 skip, and independent elevation preference.
/// 100% isolated temp directories; zero real CE binaries, zero network, zero GUI, zero audio.
/// </summary>
public sealed class CheatEngineModeCTests
{
    private const string ValidSampleCtXml = """
        <?xml version="1.0" encoding="utf-8"?>
        <CheatTable CheatEngineTableVersion="45">
          <CheatEntries>
            <CheatEntry>
              <ID>1</ID>
              <Description>"Infinite Health"</Description>
              <VariableType>4 Bytes</VariableType>
              <Address>12345678</Address>
            </CheatEntry>
          </CheatEntries>
          <Comments>Use in offline single-player mode only. Attach to game.exe after main menu.</Comments>
        </CheatTable>
        """;

    [Fact]
    public void CheatEngineLocator_AutoDetectsHighestVersionAndPreferredBinary_FromProgramFilesAndRegistry()
    {
        using var sandbox = new ProgressTestSandbox();
        string pfRoot = sandbox.CreateSubDirectory("ProgramFiles");
        string ce74Dir = Path.Combine(pfRoot, "Cheat Engine 7.4");
        string ce75Dir = Path.Combine(pfRoot, "Cheat Engine 7.5");
        Directory.CreateDirectory(ce74Dir);
        Directory.CreateDirectory(ce75Dir);

        byte[] pe64 = SyntheticFixtureFactory.CreateSyntheticPeExecutable(is64Bit: true, requireAdmin: false, salt: 1);
        byte[] pe32 = SyntheticFixtureFactory.CreateSyntheticPeExecutable(is64Bit: false, requireAdmin: true, salt: 2);

        string ce74Exe = Path.Combine(ce74Dir, "cheatengine-x86_64.exe");
        string ce75Launcher = Path.Combine(ce75Dir, "Cheat Engine.exe");
        string ce75Avx2 = Path.Combine(ce75Dir, "cheatengine-x86_64-SSE4-AVX2.exe");
        File.WriteAllBytes(ce74Exe, pe64);
        File.WriteAllBytes(ce75Launcher, pe32);
        File.WriteAllBytes(ce75Avx2, pe64);

        var locator = new CheatEngineLocator(
            programFilesRootsOverride: [pfRoot],
            uninstallRegistryProbe: static () => []);

        CheatEngineDetectionResult detected = locator.AutoDetect();
        Assert.True(detected.IsAvailable, detected.StatusMessage);
        Assert.Equal(CheatEngineResolutionSource.AutoDetectedProgramFiles, detected.Source);
        Assert.Equal(Path.GetFullPath(ce75Avx2), detected.ExecutablePath);
        Assert.Equal("x64", detected.PeMachine);
        Assert.Equal("7.5", detected.DetectedVersion);

        // Registry entry with higher version (7.6) wins over ProgramFiles 7.5.
        string ce76Dir = sandbox.CreateSubDirectory("CustomInstall", "Cheat Engine 7.6");
        string ce76Exe = Path.Combine(ce76Dir, "cheatengine-x86_64.exe");
        File.WriteAllBytes(ce76Exe, pe64);

        var regLocator = new CheatEngineLocator(
            programFilesRootsOverride: [pfRoot],
            uninstallRegistryProbe: () =>
            [
                new CheatEngineRegistryInstallEntry(
                    DisplayName: "Cheat Engine 7.6",
                    InstallLocation: ce76Dir,
                    DisplayIcon: $"\"{ce76Exe}\",0",
                    DisplayVersion: "7.6"),
            ]);

        CheatEngineDetectionResult regDetected = regLocator.Resolve(configuredExecutablePath: null);
        Assert.True(regDetected.IsAvailable);
        Assert.Equal(CheatEngineResolutionSource.AutoDetectedUninstallRegistry, regDetected.Source);
        Assert.Equal(Path.GetFullPath(ce76Exe), regDetected.ExecutablePath);
        Assert.Equal("7.6", regDetected.DetectedVersion);
    }

    [Fact]
    public void CheatEngineLocator_RejectsUncTraversalNonExeCorruptPeAndNeverSurfacesExternalDownloadLinksWhenMissing()
    {
        using var sandbox = new ProgressTestSandbox();
        string emptyPf = sandbox.CreateSubDirectory("EmptyProgramFiles");
        var locator = new CheatEngineLocator(
            programFilesRootsOverride: [emptyPf],
            uninstallRegistryProbe: static () => []);

        // 1. Missing installation returns calm local-only message (zero download links or website guidance).
        CheatEngineDetectionResult missing = locator.Resolve(null);
        Assert.False(missing.IsAvailable);
        Assert.Equal(CheatEngineResolutionSource.NotFound, missing.Source);
        Assert.False(string.IsNullOrWhiteSpace(missing.StatusMessage));
        Assert.DoesNotContain("cheatengine.org", missing.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("http://", missing.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("https://", missing.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("官网", missing.StatusMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("下载", missing.StatusMessage, StringComparison.Ordinal);

        // 2. UNC path rejected.
        CheatEngineDetectionResult unc = locator.ValidateExecutablePath(@"\\evil-server\share\cheatengine-x86_64.exe");
        Assert.False(unc.IsAvailable);
        Assert.Equal(CheatEngineResolutionSource.InvalidConfiguredPath, unc.Source);

        // 3. Relative traversal rejected.
        CheatEngineDetectionResult rel = locator.ValidateExecutablePath(@"C:\Program Files\..\Windows\notepad.exe");
        Assert.False(rel.IsAvailable);

        // 4. Non-.exe rejected.
        string txtFile = Path.Combine(sandbox.RootDirectory, "not_ce.txt");
        File.WriteAllText(txtFile, "hello", Encoding.UTF8);
        Assert.False(locator.ValidateExecutablePath(txtFile).IsAvailable);

        // 5. Corrupt/non-PE .exe rejected without surfacing external download URLs.
        string fakeExe = Path.Combine(sandbox.RootDirectory, "fake_ce.exe");
        File.WriteAllText(fakeExe, "<html>not a PE binary</html>", Encoding.UTF8);
        CheatEngineDetectionResult badPe = locator.Resolve(fakeExe);
        Assert.False(badPe.IsAvailable);
        Assert.Equal(CheatEngineResolutionSource.InvalidConfiguredPath, badPe.Source);
        Assert.DoesNotContain("cheatengine.org", badPe.StatusMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("cheatengine.org", badPe.ValidationError ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("官网", badPe.StatusMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("下载", badPe.StatusMessage ?? string.Empty, StringComparison.Ordinal);

        // 6. Valid local PE stub accepted as UserConfigured.
        string validStub = Path.Combine(sandbox.RootDirectory, "cheatengine-x86_64.exe");
        File.WriteAllBytes(validStub, SyntheticFixtureFactory.CreateSyntheticPeExecutable(is64Bit: true, requireAdmin: false));
        CheatEngineDetectionResult ok = locator.Resolve(validStub);
        Assert.True(ok.IsAvailable, ok.ValidationError);
        Assert.Equal(CheatEngineResolutionSource.UserConfigured, ok.Source);
        Assert.Equal(Path.GetFullPath(validStub), ok.ExecutablePath);
    }

    [Fact]
    public async Task TrainerCatalogService_ImportStandaloneCtAndCetrainer_PinsSha256PreservesCommentsAndBlocksToctou()
    {
        await using var sandbox = new ProgressTestSandbox();
        var game = await SeedTier0GameAsync(sandbox);
        var catalog = CreateCatalogService(sandbox);

        // 1. Standalone .ct XML import
        string ctPath = Path.Combine(sandbox.RootDirectory, "HollowKnight_v1.5.ct");
        await File.WriteAllTextAsync(ctPath, ValidSampleCtXml, Encoding.UTF8);

        TrainerImportResult ctImport = await catalog.ImportLocalAsync(game.GameId, ctPath);
        Assert.True(ctImport.Succeeded, ctImport.Message);
        Assert.NotNull(ctImport.Trainer);
        Assert.Equal(TrainerProviderKind.LocalImport, ctImport.Trainer!.Provider);
        Assert.Equal(TrainerArtifactKind.CheatTable, ctImport.Trainer.ArtifactKind);
        Assert.True(ctImport.Trainer.IsCheatEngineArtifact);
        Assert.Equal(64, ctImport.Trainer.FileSha256.Length);
        Assert.EndsWith(".ct", ctImport.Trainer.SandboxRelativePath, StringComparison.OrdinalIgnoreCase);

        // Embedded <Comments> extracted safely as read-only companion note
        Assert.Single(ctImport.CompanionReadmes);
        Assert.Contains("offline single-player", ctImport.CompanionReadmes[0].Content, StringComparison.Ordinal);

        IReadOnlyList<TrainerCompanionReadmeDto> fetchedReadmes = await catalog.GetCompanionReadmesAsync(ctImport.Trainer.TrainerId);
        Assert.Single(fetchedReadmes);

        // Pre-launch TOCTOU verification passes before tamper and rejects immediately after tamper.
        TrainerIntegrityReport okVerify = await catalog.VerifyAsync(ctImport.Trainer.TrainerId);
        Assert.True(okVerify.IsValid, okVerify.FailureMessage);
        Assert.True(okVerify.HashMatches);

        string sandboxRoot = sandbox.Paths.TrainerSandboxDirectory;
        string pinnedFile = Path.Combine(sandboxRoot, ctImport.Trainer.SandboxRelativePath);
        await File.AppendAllTextAsync(pinnedFile, "<!-- tampered -->", Encoding.UTF8);

        TrainerIntegrityReport tamperedVerify = await catalog.VerifyAsync(ctImport.Trainer.TrainerId);
        Assert.False(tamperedVerify.IsValid);
        Assert.False(tamperedVerify.HashMatches);

        // 2. Standalone .cetrainer (CHEAT binary header)
        string binCeTrainerPath = Path.Combine(sandbox.RootDirectory, "game_trainer.cetrainer");
        byte[] cheatPayload = Encoding.ASCII.GetBytes("CHEAT").Concat(new byte[64]).ToArray();
        await File.WriteAllBytesAsync(binCeTrainerPath, cheatPayload);

        TrainerImportResult binImport = await catalog.ImportLocalAsync(game.GameId, binCeTrainerPath);
        Assert.True(binImport.Succeeded, binImport.Message);
        Assert.Equal(TrainerArtifactKind.CheatEngineTrainer, binImport.Trainer!.ArtifactKind);

        // 3. Standalone .cetrainer (PE stub)
        string peCeTrainerPath = Path.Combine(sandbox.RootDirectory, "game_pe.cetrainer");
        await File.WriteAllBytesAsync(peCeTrainerPath, SyntheticFixtureFactory.CreateSyntheticPeExecutable(is64Bit: true));

        TrainerImportResult peImport = await catalog.ImportLocalAsync(game.GameId, peCeTrainerPath);
        Assert.True(peImport.Succeeded, peImport.Message);
        Assert.Equal(TrainerArtifactKind.CheatEngineTrainer, peImport.Trainer!.ArtifactKind);
    }

    [Fact]
    public async Task TrainerCatalogService_RejectsXxeDtdMaliciousCtCorruptXmlAndDisguisedFiles()
    {
        await using var sandbox = new ProgressTestSandbox();
        var game = await SeedTier0GameAsync(sandbox);
        var catalog = CreateCatalogService(sandbox);

        // 1. XXE / DTD entity attack in standalone .ct MUST be rejected.
        string xxeXml = """
            <?xml version="1.0" encoding="utf-8"?>
            <!DOCTYPE CheatTable [
              <!ENTITY secret SYSTEM "file:///C:/Windows/win.ini">
            ]>
            <CheatTable><Comments>&secret;</Comments></CheatTable>
            """;
        string xxePath = Path.Combine(sandbox.RootDirectory, "malicious_xxe.ct");
        await File.WriteAllTextAsync(xxePath, xxeXml, Encoding.UTF8);

        TrainerImportResult xxeResult = await catalog.ImportLocalAsync(game.GameId, xxePath);
        Assert.False(xxeResult.Succeeded);
        Assert.Equal(TrainerImportFailureKind.InvalidMagicOrFormat, xxeResult.FailureKind);
        Assert.Contains("XXE", xxeResult.Message, StringComparison.OrdinalIgnoreCase);

        // 2. Disguised HTML saved as .ct rejected.
        string htmlCt = Path.Combine(sandbox.RootDirectory, "disguised.ct");
        await File.WriteAllTextAsync(htmlCt, "<html><body>not a cheat table</body></html>", Encoding.UTF8);
        TrainerImportResult htmlResult = await catalog.ImportLocalAsync(game.GameId, htmlCt);
        Assert.False(htmlResult.Succeeded);
        Assert.Equal(TrainerImportFailureKind.InvalidMagicOrFormat, htmlResult.FailureKind);

        // 3. Truncated / corrupt .cetrainer rejected.
        string corruptCeTrainer = Path.Combine(sandbox.RootDirectory, "corrupt.cetrainer");
        await File.WriteAllBytesAsync(corruptCeTrainer, Encoding.ASCII.GetBytes("CHEAT123"));
        TrainerImportResult corruptResult = await catalog.ImportLocalAsync(game.GameId, corruptCeTrainer);
        Assert.False(corruptResult.Succeeded);
        Assert.Equal(TrainerImportFailureKind.InvalidMagicOrFormat, corruptResult.FailureKind);

        // 4. Archive containing XXE .ct alongside a valid .exe MUST still reject the entire import!
        byte[] xxeZipBytes = SyntheticFixtureFactory.CreateZipBytes(
            ("safe.exe", SyntheticFixtureFactory.CreateSyntheticPeExecutable(), 0),
            ("evil.ct", Encoding.UTF8.GetBytes(xxeXml), 0));
        string xxeZipPath = Path.Combine(sandbox.RootDirectory, "mixed_xxe.zip");
        await File.WriteAllBytesAsync(xxeZipPath, xxeZipBytes);

        TrainerImportResult xxeZipResult = await catalog.ImportLocalAsync(game.GameId, xxeZipPath);
        Assert.False(xxeZipResult.Succeeded);
        Assert.Equal(TrainerImportFailureKind.InvalidMagicOrFormat, xxeZipResult.FailureKind);
    }

    [Fact]
    public async Task TrainerCatalogService_ImportZipWithCtReadmeSizeCapZipSlipAndMultiEntryPicker()
    {
        await using var sandbox = new ProgressTestSandbox();
        var game = await SeedTier0GameAsync(sandbox);
        var catalog = CreateCatalogService(sandbox);

        // 1. Zip with .ct + README.txt + oversized 90 KiB notes.md -> preserves readmes & caps at 64 KiB.
        string readmeText = "Step 1: Launch game in offline mode.\nStep 2: Attach Cheat Engine.\n";
        string oversizedNotes = new string('A', 90 * 1024);
        byte[] zipBytes = SyntheticFixtureFactory.CreateZipBytes(
            ("tables/game.ct", Encoding.UTF8.GetBytes(ValidSampleCtXml), 0),
            ("README.txt", Encoding.UTF8.GetBytes(readmeText), 0),
            ("notes.md", Encoding.UTF8.GetBytes(oversizedNotes), 0));
        string zipPath = Path.Combine(sandbox.RootDirectory, "table_pack.zip");
        await File.WriteAllBytesAsync(zipPath, zipBytes);

        TrainerImportResult import = await catalog.ImportLocalAsync(game.GameId, zipPath);
        Assert.True(import.Succeeded, import.Message);
        Assert.Equal(TrainerArtifactKind.CheatTable, import.Trainer!.ArtifactKind);
        Assert.True(import.CompanionReadmes.Count >= 2);
        Assert.Equal("README.txt", import.CompanionReadmes[0].RelativePath);
        Assert.False(import.CompanionReadmes[0].IsTruncated);
        Assert.Contains("offline mode", import.CompanionReadmes[0].Content, StringComparison.Ordinal);

        TrainerCompanionReadmeDto? notesDto = import.CompanionReadmes.FirstOrDefault(r => r.RelativePath == "notes.md");
        Assert.NotNull(notesDto);
        Assert.True(notesDto!.IsTruncated);
        Assert.True(notesDto.Content.Length <= TrainerCompanionReadmeReader.MaxCharsPerPreview);

        // 2. Zip-Slip attack inside .ct archive strictly rejected.
        byte[] slipZip = SyntheticFixtureFactory.CreateZipBytes(
            ("../escape.ct", Encoding.UTF8.GetBytes(ValidSampleCtXml), 0));
        string slipPath = Path.Combine(sandbox.RootDirectory, "slip_table.zip");
        await File.WriteAllBytesAsync(slipPath, slipZip);

        TrainerImportResult slipResult = await catalog.ImportLocalAsync(game.GameId, slipPath);
        Assert.False(slipResult.Succeeded);
        Assert.Equal(TrainerImportFailureKind.ZipSlipRejected, slipResult.FailureKind);

        // 3. Archive with multiple entries (.ct + .exe) requires explicit selection and completes cleanly on selection.
        byte[] multiZip = SyntheticFixtureFactory.CreateZipBytes(
            ("trainer.exe", SyntheticFixtureFactory.CreateSyntheticPeExecutable(), 0),
            ("advanced.ct", Encoding.UTF8.GetBytes(ValidSampleCtXml), 0));
        string multiPath = Path.Combine(sandbox.RootDirectory, "multi_pack.zip");
        await File.WriteAllBytesAsync(multiPath, multiZip);

        TrainerImportResult firstAttempt = await catalog.ImportLocalAsync(game.GameId, multiPath);
        Assert.False(firstAttempt.Succeeded);
        Assert.Equal(TrainerImportFailureKind.MultipleExecutablesSelectionRequired, firstAttempt.FailureKind);
        Assert.Equal(2, firstAttempt.CandidateExecutables.Count);
        Assert.Contains(firstAttempt.CandidateExecutables, c => c.ArtifactKind == TrainerArtifactKind.CheatTable && c.RelativePath == "advanced.ct");
        Assert.Contains(firstAttempt.CandidateExecutables, c => c.ArtifactKind == TrainerArtifactKind.Executable && c.RelativePath == "trainer.exe");

        TrainerImportResult chosenResult = await catalog.ImportLocalWithExecutableSelectionAsync(game.GameId, multiPath, "advanced.ct");
        Assert.True(chosenResult.Succeeded, chosenResult.Message);
        Assert.Equal(TrainerArtifactKind.CheatTable, chosenResult.Trainer!.ArtifactKind);
    }

    [Fact]
    public async Task TrainerRuntimeService_ModeCLaunch_EnforcesSafetyGateSnapshotToctouSkipsA0AndRespectsElevation()
    {
        await using var sandbox = new ProgressTestSandbox();
        var game = await SeedTier0GameAsync(sandbox);
        var catalog = CreateCatalogService(sandbox);

        string ctPath = Path.Combine(sandbox.RootDirectory, "singleplayer.ct");
        await File.WriteAllTextAsync(ctPath, ValidSampleCtXml, Encoding.UTF8);
        TrainerImportResult imported = await catalog.ImportLocalAsync(game.GameId, ctPath);
        Assert.True(imported.Succeeded, imported.Message);
        string trainerId = imported.Trainer!.TrainerId;

        string fakeCeExe = Path.Combine(sandbox.RootDirectory, "cheatengine-x86_64.exe");
        await File.WriteAllBytesAsync(fakeCeExe, SyntheticFixtureFactory.CreateSyntheticPeExecutable(is64Bit: true, requireAdmin: false));

        var safetyGate = new FakeSafetyGate();
        var snapshots = new FakeSnapshotService();
        var audio = new FakeAudioController();
        var backend = new FakeBackend();
        var gameLaunch = new FakeGameLaunchService();

        // 1. Missing Cheat Engine -> blocked with local-only Settings notice (zero external download URLs/guidance).
        var emptyPf = sandbox.CreateSubDirectory("NoCe");
        var missingLocator = new CheatEngineLocator([emptyPf], static () => []);
        await using (var runtimeMissingCe = new TrainerRuntimeService(
            sandbox.Database,
            sandbox.Paths,
            safetyGate,
            catalog,
            snapshots,
            audio,
            backend,
            gameLaunch,
            cheatEngineLocator: missingLocator))
        {
            TrainerLaunchOutcome missingOutcome = await runtimeMissingCe.LaunchAsync(trainerId, new TrainerLaunchOptions());
            Assert.False(missingOutcome.Succeeded);
            Assert.Equal(TrainerLaunchFailureKind.CheatEngineNotConfigured, missingOutcome.FailureKind);
            Assert.False(string.IsNullOrWhiteSpace(missingOutcome.Message));
            Assert.Contains("设置 → 修改器", missingOutcome.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("cheatengine.org", missingOutcome.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("http://", missingOutcome.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("https://", missingOutcome.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("官网", missingOutcome.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("下载", missingOutcome.Message, StringComparison.Ordinal);
            Assert.Equal(0, backend.ActivateCalls);

            // Invalid configured path also blocks cleanly without external download links.
            string invalidCeFile = Path.Combine(sandbox.RootDirectory, "not_a_pe.exe");
            await File.WriteAllTextAsync(invalidCeFile, "corrupt", Encoding.UTF8);
            await sandbox.Database.SaveTrainerSettingsAsync(new TrainerSettingsDto
            {
                CheatEngineExecutablePath = invalidCeFile,
            });
            TrainerLaunchOutcome invalidOutcome = await runtimeMissingCe.LaunchAsync(trainerId, new TrainerLaunchOptions());
            Assert.False(invalidOutcome.Succeeded);
            Assert.Equal(TrainerLaunchFailureKind.CheatEngineExecutableInvalid, invalidOutcome.FailureKind);
            Assert.False(string.IsNullOrWhiteSpace(invalidOutcome.Message));
            Assert.DoesNotContain("cheatengine.org", invalidOutcome.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("官网", invalidOutcome.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("下载", invalidOutcome.Message, StringComparison.Ordinal);
            Assert.Equal(0, backend.ActivateCalls);
        }

        // 2. Tier 2/3 blocked by SafetyGate -> rejected BEFORE CE lookup, snapshot, or backend!
        safetyGate.NextDecision = new TrainerAllowanceDecision
        {
            Outcome = TrainerAllowanceOutcome.BlockedByTier,
            IsAllowed = false,
            Message = "Tier 3 受保护网游禁止启动任何修改表。",
            StaticGameTier = AntiCheatTier.Tier3,
            GuardPhase = AntiCheatGuardPhase.IdleSafe,
        };

        await sandbox.Database.SaveTrainerSettingsAsync(new TrainerSettingsDto
        {
            CheatEngineExecutablePath = fakeCeExe,
            CheatEnginePreferElevated = false, // Level 1 Medium IL preference
        });

        await using var runtime = new TrainerRuntimeService(
            sandbox.Database,
            sandbox.Paths,
            safetyGate,
            catalog,
            snapshots,
            audio,
            backend,
            gameLaunch,
            cheatEngineLocator: new CheatEngineLocator([emptyPf], static () => []));

        TrainerLaunchOutcome blockedOutcome = await runtime.LaunchAsync(trainerId, new TrainerLaunchOptions());
        Assert.False(blockedOutcome.Succeeded);
        Assert.Equal(TrainerLaunchFailureKind.SafetyGateBlocked, blockedOutcome.FailureKind);
        Assert.Equal(0, snapshots.CreateCalls);
        Assert.Equal(0, backend.ActivateCalls);

        // 3. Happy path with Tier 0 allowed -> triggers pre-trainer snapshot, SKIPS FLiNG A0, passes Mode C spec & Level 1 preference!
        safetyGate.NextDecision = new TrainerAllowanceDecision
        {
            Outcome = TrainerAllowanceOutcome.Allowed,
            IsAllowed = true,
            Message = "Tier 0",
            StaticGameTier = AntiCheatTier.Tier0,
            GuardPhase = AntiCheatGuardPhase.IdleSafe,
        };

        TrainerLaunchOutcome okOutcome = await runtime.LaunchAsync(trainerId, new TrainerLaunchOptions
        {
            CreatePreTrainerSnapshot = true,
            StopWithGameExit = true,
            HideOriginalWindow = true, // Mode C must force visible CE GUI so player can interact with the .ct table.
        });
        Assert.True(okOutcome.Succeeded, okOutcome.Message);
        Assert.Equal(1, snapshots.CreateCalls);
        Assert.Equal(1, audio.PrepareCalls);
        Assert.False(audio.LastPolicy!.EnableA0); // CRITICAL: FLiNG A0 INI/MIDI pre-write MUST be skipped for CE!
        Assert.Equal(1, backend.ActivateCalls);
        Assert.Equal(TrainerArtifactKind.CheatTable, backend.LastSpec!.ArtifactKind);
        Assert.Equal(Path.GetFullPath(fakeCeExe), backend.LastSpec.CheatEngineExecutablePath);
        Assert.False(backend.LastSpec.CheatEnginePreferElevated);
        Assert.False(backend.LastSpec.Options.HideOriginalWindow);
        Assert.Contains(okOutcome.Session!.SessionId, safetyGate.StartedSessions);

        // 4. Stop cleanly and verify TOCTOU hash tamper blocks subsequent launch.
        await runtime.StopAsync(okOutcome.Session.SessionId);
        Assert.Contains(okOutcome.Session.SessionId, safetyGate.EndedSessions);

        string sandboxedCt = Path.Combine(sandbox.Paths.TrainerSandboxDirectory, imported.Trainer.SandboxRelativePath);
        await File.AppendAllTextAsync(sandboxedCt, "\n<!-- tampered -->", Encoding.UTF8);

        TrainerLaunchOutcome tamperedOutcome = await runtime.LaunchAsync(trainerId, new TrainerLaunchOptions());
        Assert.False(tamperedOutcome.Succeeded);
        Assert.Equal(TrainerLaunchFailureKind.IntegrityHashMismatch, tamperedOutcome.FailureKind);
        Assert.Equal(1, backend.ActivateCalls);
    }

    [Fact]
    public async Task SpawnDatabase_TrainerSettings_PersistsCheatEnginePathAndElevationWithoutSchemaBump()
    {
        await using var sandbox = new ProgressTestSandbox();
        await sandbox.Database.InitializeAsync();

        // Schema must remain v6 (zero DB schema bump!).
        Assert.Equal(6, await sandbox.Database.GetSchemaVersionAsync());

        TrainerSettingsDto defaults = await sandbox.Database.GetTrainerSettingsAsync();
        Assert.Null(defaults.CheatEngineExecutablePath);
        Assert.True(defaults.CheatEnginePreferElevated);

        await sandbox.Database.SaveTrainerSettingsAsync(defaults with
        {
            CheatEngineExecutablePath = @"C:\Tools\Cheat Engine 7.5\cheatengine-x86_64.exe",
            CheatEnginePreferElevated = false,
        });

        TrainerSettingsDto reloaded = await sandbox.Database.GetTrainerSettingsAsync();
        Assert.Equal(@"C:\Tools\Cheat Engine 7.5\cheatengine-x86_64.exe", reloaded.CheatEngineExecutablePath);
        Assert.False(reloaded.CheatEnginePreferElevated);

        await sandbox.Database.SaveTrainerSettingsAsync(reloaded with
        {
            CheatEngineExecutablePath = null,
            CheatEnginePreferElevated = true,
        });

        TrainerSettingsDto cleared = await sandbox.Database.GetTrainerSettingsAsync();
        Assert.Null(cleared.CheatEngineExecutablePath);
        Assert.True(cleared.CheatEnginePreferElevated);
    }

    private static async Task<GameRecord> SeedTier0GameAsync(ProgressTestSandbox sandbox)
    {
        string gameDir = sandbox.CreateSubDirectory("Games", "SinglePlayerDemo");
        string exePath = Path.Combine(gameDir, "game.exe");
        await File.WriteAllBytesAsync(exePath, SyntheticFixtureFactory.CreateSyntheticPeExecutable());

        var game = new GameRecord
        {
            GameId = "game-ce-demo-01",
            Title = "Single Player Demo",
            InstallDir = gameDir,
            ExecutableRelPath = "game.exe",
            PlatformSource = PlatformSource.SteamLocal,
            AntiCheatTier = AntiCheatTier.Tier0,
        };
        await sandbox.Database.UpsertGameAsync(game);
        return game;
    }

    private static TrainerCatalogService CreateCatalogService(ProgressTestSandbox sandbox)
    {
        var mockHttp = new HttpClient(new RecordingMockHttpHandler(_ => new HttpResponseMessage(System.Net.HttpStatusCode.NotFound)));
        return new TrainerCatalogService(
            database: sandbox.Database,
            paths: sandbox.Paths,
            titleResolver: new CanonicalTitleResolver(sandbox.Database, mockHttp),
            discoveryClient: new FlingCleanRoomDiscoveryClient(sandbox.Paths, mockHttp),
            downloader: new TrainerSafeDownloader(mockHttp),
            archiveExtractor: new TrainerArchiveExtractor());
    }

    private sealed class FakeSafetyGate : ITrainerSafetyGate
    {
        public bool IsWatchdogActive => StartedSessions.Count > EndedSessions.Count;
        public List<string> StartedSessions { get; } = [];
        public List<string> EndedSessions { get; } = [];
        public TrainerAllowanceDecision NextDecision { get; set; } = new()
        {
            Outcome = TrainerAllowanceOutcome.Allowed,
            IsAllowed = true,
            Message = "Tier 0",
            StaticGameTier = AntiCheatTier.Tier0,
            GuardPhase = AntiCheatGuardPhase.IdleSafe,
        };

        public event EventHandler<TrainerEmergencyStopEvent>? EmergencyStopTriggered
        {
            add { }
            remove { }
        }

        public Task<FourLayerAntiCheatReport> InspectGameFourLayerAsync(GameRecord game, bool allowOnlineLookup = true, CancellationToken ct = default) =>
            Task.FromResult(new FourLayerAntiCheatReport { EffectiveTier = game.AntiCheatTier, HasSinglePlayerCategory = true });

        public Task<LiveAntiCheatProbeReport> ProbeLiveAntiCheatAsync(CancellationToken ct = default) =>
            Task.FromResult(new LiveAntiCheatProbeReport());

        public Task<VerifiedOfflineBypass> EvaluateOfflineBypassAsync(GameRecord game, CancellationToken ct = default) =>
            Task.FromResult(new VerifiedOfflineBypass { GameId = game.GameId, StaticAntiCheatTier = game.AntiCheatTier, IsLiveAntiCheatClear = true });

        public Task<TrainerAllowanceDecision> EvaluateTrainerAllowanceAsync(GameRecord game, bool strictVanguardMode = false, CancellationToken ct = default) =>
            Task.FromResult(NextDecision);

        public void NotifyTrainerSessionStarted(string sessionId, string gameId) => StartedSessions.Add(sessionId);
        public void NotifyTrainerSessionEnded(string sessionId) => EndedSessions.Add(sessionId);
    }

    private sealed class FakeSnapshotService : IPreTrainerSaveSnapshotService
    {
        public int CreateCalls { get; private set; }

        public Task<PreTrainerSnapshotResult> CreateAsync(string gameId, string? trainerId, CancellationToken ct = default)
        {
            CreateCalls++;
            return Task.FromResult(new PreTrainerSnapshotResult
            {
                Succeeded = true,
                Status = PreTrainerSnapshotStatus.Completed,
                Snapshot = new PreTrainerSnapshotRecord
                {
                    SnapshotId = "snap-ce-1",
                    GameId = gameId,
                    TrainerId = trainerId,
                    Status = PreTrainerSnapshotStatus.Completed,
                    FileCount = 1,
                    TotalBytes = 512,
                },
            });
        }

        public Task<IReadOnlyList<PreTrainerSnapshotRecord>> ListAsync(string gameId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<PreTrainerSnapshotRecord>>([]);

        public Task<PreTrainerRestoreResult> RestoreAsync(string snapshotId, CancellationToken ct = default) =>
            Task.FromResult(new PreTrainerRestoreResult { Succeeded = false });
    }

    private sealed class FakeAudioController : ITrainerAudioController
    {
        public int PrepareCalls { get; private set; }
        public TrainerAudioPolicy? LastPolicy { get; private set; }

        public event Func<IReadOnlyList<int>, bool, double, CancellationToken, Task>? FallbackRequired
        {
            add { }
            remove { }
        }

        public Task PrepareAsync(TrainerAudioPolicy policy, string sandboxRoot, CancellationToken ct = default)
        {
            PrepareCalls++;
            LastPolicy = policy;
            return Task.CompletedTask;
        }

        public void TrackProcess(int pid) { }
        public Task ApplyPolicyAsync(TrainerAudioPolicy policy, CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeBackend : ITrainerBackend
    {
        public string BackendKind => "ExternalTrainer";
        public int ActivateCalls { get; private set; }
        public TrainerLaunchSpec? LastSpec { get; private set; }

        public Task<TrainerSessionHandle> ActivateSessionAsync(TrainerLaunchSpec spec, CancellationToken ct = default)
        {
            ActivateCalls++;
            LastSpec = spec;
            return Task.FromResult(new TrainerSessionHandle
            {
                SessionId = spec.SessionId,
                GameId = spec.GameId,
                TrainerId = spec.TrainerId,
                BackendKind = BackendKind,
                ElevationLevel = spec.CheatEnginePreferElevated
                    ? TrainerElevationLevel.Level2HighIlUac
                    : TrainerElevationLevel.Level1MediumIl,
                WorkerProcessId = 4321,
                TrainerProcessId = 5432,
            });
        }

        public Task TriggerEntryAsync(string sessionId, string entryId, bool targetEnabled, CancellationToken ct = default) => Task.CompletedTask;
        public Task ShutdownAllImmediatelyAsync(TrainerShutdownReason reason, CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeGameLaunchService : IGameLaunchService
    {
        public IReadOnlyDictionary<string, ActiveGameSession> ActiveSessions { get; } = new Dictionary<string, ActiveGameSession>();

        public event EventHandler<ActiveGameSessionChangedEvent>? SessionChanged
        {
            add { }
            remove { }
        }

        public ActiveGameSession? GetActiveSession(string gameId) => null;
        public Task<GameLaunchResult> LaunchGameAsync(string gameId, CancellationToken cancellationToken = default) =>
            Task.FromResult(GameLaunchResult.Failure("STUB", "stub"));
        public Task<bool> StopGameAsync(string gameId, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public void RegisterTrustedOverlayWindow(nint windowHandle, int processId) { }
        public void UnregisterTrustedOverlayWindow(nint windowHandle) { }
    }
}
