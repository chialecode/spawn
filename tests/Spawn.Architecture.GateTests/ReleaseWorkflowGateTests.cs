using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace Spawn.Architecture.GateTests;

/// <summary>
/// Structural security and supply-chain gate for <c>.github/workflows/release.yml</c>
/// (ADR-0007 §3.2, M3-W11, <c>M3-A-21</c>).
/// Parsed using .NET BCL only (zero external YAML packages).
/// </summary>
public sealed class ReleaseWorkflowGateTests
{
    private const string ExpectedNsis313ZipUrl =
        "https://downloads.sourceforge.net/project/nsis/NSIS%203/3.13/nsis-3.13.zip";

    private const string ExpectedNsis313ZipSha256 =
        "ba63dffc4410ee89193e1cb5a41989991bd77c61068da17e3156d136b7b0b3d8";

    private const string ExpectedUploadArtifactRef =
        "actions/upload-artifact@cf430e030ddbb5b0abf93d22962f4752f3646cd9";

    private const string ExpectedCacheActionRef =
        "actions/cache@55cc8345863c7cc4c66a329aec7e433d2d1c52a9";

    private static readonly Regex PinnedActionRefRegex = new(
        @"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+(?:/[A-Za-z0-9_./-]+)?@[0-9a-f]{40}$",
        RegexOptions.Compiled);

    private static readonly string[] ExpectedJobOrder = ["plan", "audit", "check", "build"];
    private static readonly string[] ExpectedAuditNeeds = ["plan"];
    private static readonly string[] ExpectedCheckNeeds = ["plan"];
    private static readonly string[] ExpectedBuildNeeds = ["plan", "check"];

    [Fact]
    public void ReleaseWorkflow_TriggersPermissionsAndConcurrency_EnforceStrictScheduleAndBareDispatchOnly()
    {
        ParsedWorkflow workflow = LoadReleaseWorkflow();

        // 0. Workflow name MUST be Release Build Check.
        Assert.Equal("name: Release Build Check", workflow.GetTopLevelBlock("name").Trim());

        // 1. Triggers: ONLY schedule ("0 0 * * 1") and bare workflow_dispatch (no inputs, no publish).
        Assert.Equal(
            new HashSet<string>(StringComparer.Ordinal) { "schedule", "workflow_dispatch" },
            workflow.TriggerKeys);
        Assert.DoesNotContain("push", workflow.TriggerKeys);
        Assert.DoesNotContain("pull_request", workflow.TriggerKeys);
        Assert.DoesNotContain("pull_request_target", workflow.TriggerKeys);

        string onBlock = workflow.GetTopLevelBlock("on");
        Assert.Matches(new Regex(@"-\s+cron:\s*[""']0 0 \* \* 1[""']", RegexOptions.Multiline), onBlock);

        string workflowDispatchBlock = ExtractNestedMappingBlock(onBlock, "workflow_dispatch", parentIndent: 0);
        Assert.Equal("workflow_dispatch:", workflowDispatchBlock.Trim());
        Assert.DoesNotContain("inputs:", onBlock, StringComparison.Ordinal);
        Assert.DoesNotContain("publish", onBlock, StringComparison.OrdinalIgnoreCase);

        // 2. Top-level permissions MUST be explicitly empty: `permissions: {}`.
        string permissionsBlock = workflow.GetTopLevelBlock("permissions").Trim();
        Assert.Equal("permissions: {}", permissionsBlock);

        // 3. Top-level concurrency MUST serialize weekly build checks without canceling in-progress runs.
        string concurrencyBlock = workflow.GetTopLevelBlock("concurrency");
        Assert.Matches(new Regex(@"^\s+group:\s*release-build-check\s*$", RegexOptions.Multiline), concurrencyBlock);
        Assert.Matches(new Regex(@"^\s+cancel-in-progress:\s*false\s*$", RegexOptions.Multiline), concurrencyBlock);
    }

    [Fact]
    public void ReleaseWorkflow_OptionAFourJobGraphAndReadOnlyPermissions_GateHeavyJobsOnMainHeadChange()
    {
        ParsedWorkflow workflow = LoadReleaseWorkflow();
        string repoRoot = LocateRepositoryRoot();
        string workflowText = File.ReadAllText(Path.Combine(repoRoot, ".github", "workflows", "release.yml"));

        // Exact Option A 4-job graph: plan -> audit (idle week) | check -> build (active week / dispatch).
        Assert.Equal(ExpectedJobOrder, workflow.Jobs.Keys.ToArray());
        Assert.DoesNotContain("publish", workflow.Jobs.Keys);

        ParsedJob plan = workflow.Jobs["plan"];
        ParsedJob audit = workflow.Jobs["audit"];
        ParsedJob check = workflow.Jobs["check"];
        ParsedJob build = workflow.Jobs["build"];

        // Runners
        Assert.Equal("ubuntu-24.04", plan.RunsOn);
        Assert.Equal("ubuntu-24.04", audit.RunsOn);
        Assert.Equal("windows-2025", check.RunsOn);
        Assert.Equal("windows-2025", build.RunsOn);

        // Dependencies (needs)
        Assert.Empty(plan.Needs);
        Assert.Equal(ExpectedAuditNeeds, audit.Needs);
        Assert.Equal(ExpectedCheckNeeds, check.Needs);
        Assert.Equal(ExpectedBuildNeeds, build.Needs);

        // Environment boundaries
        Assert.Null(plan.Environment);
        Assert.Null(audit.Environment);
        Assert.Null(check.Environment);
        Assert.Equal("release", build.Environment);

        // Every job must guard strictly on main, with Option A run_heavy gate (never needs.plan.outputs.release).
        const string MainRefGuard = "github.ref == 'refs/heads/main'";
        Assert.Equal(MainRefGuard, plan.IfCondition?.Trim());
        Assert.Equal("github.ref == 'refs/heads/main' && needs.plan.outputs.run_heavy != 'true'", audit.IfCondition?.Trim());
        Assert.Equal("github.ref == 'refs/heads/main' && needs.plan.outputs.run_heavy == 'true'", check.IfCondition?.Trim());
        Assert.Equal("github.ref == 'refs/heads/main' && needs.plan.outputs.run_heavy == 'true'", build.IfCondition?.Trim());
        Assert.DoesNotContain("needs.plan.outputs.release", workflowText, StringComparison.Ordinal);

        // Plan outputs, release plan command, and HEAD-changed API gate (workflow_dispatch override + fail-open).
        Assert.Matches(new Regex(@"^\s+version:\s*\$\{\{\s*steps\.plan\.outputs\.version\s*\}\}\s*$", RegexOptions.Multiline), plan.RawBlock);
        Assert.Matches(new Regex(@"^\s+run_heavy:\s*\$\{\{\s*steps\.gate\.outputs\.run_heavy\s*\}\}\s*$", RegexOptions.Multiline), plan.RawBlock);
        Assert.Contains("python3 -B scripts/release.py --plan", plan.AllRunScripts, StringComparison.Ordinal);
        Assert.Contains("workflow_dispatch", plan.AllRunScripts, StringComparison.Ordinal);
        Assert.Contains("GITHUB_RUN_ID", plan.AllRunScripts, StringComparison.Ordinal);
        Assert.Contains("actions/workflows/release.yml/runs", plan.AllRunScripts, StringComparison.Ordinal);
        Assert.Contains("fail-open", plan.AllRunScripts, StringComparison.OrdinalIgnoreCase);

        // Least privilege: ALL jobs strictly read-only (`plan`: contents+actions read; others: contents read), ZERO write anywhere.
        var planPermissions = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["contents"] = "read",
            ["actions"] = "read",
        };
        var readOnlyContents = new Dictionary<string, string>(StringComparer.Ordinal) { ["contents"] = "read" };
        Assert.Equal(planPermissions, plan.Permissions);
        Assert.Equal(readOnlyContents, audit.Permissions);
        Assert.Equal(readOnlyContents, check.Permissions);
        Assert.Equal(readOnlyContents, build.Permissions);

        foreach (ParsedJob job in workflow.Jobs.Values)
        {
            Assert.NotEmpty(job.Permissions);
            foreach (var (scope, level) in job.Permissions)
            {
                Assert.False(
                    level.Contains("write", StringComparison.OrdinalIgnoreCase),
                    $"Job '{job.Name}' must not request write permission on '{scope}' (found '{level}').");
            }
        }

        // Idle-week Linux audit runs NuGet vulnerability audit, check_docs.py, and git diff --check.
        Assert.Contains("EnableWindowsTargeting", audit.RawBlock, StringComparison.Ordinal);
        Assert.Contains("dotnet restore Spawn.sln -p:EnableWindowsTargeting=true", audit.AllRunScripts, StringComparison.Ordinal);
        Assert.Contains("dotnet", audit.AllRunScripts, StringComparison.Ordinal);
        Assert.Contains("--vulnerable", audit.AllRunScripts, StringComparison.Ordinal);
        Assert.Contains("--include-transitive", audit.AllRunScripts, StringComparison.Ordinal);
        Assert.Contains("python3 -B scripts/check_docs.py", audit.AllRunScripts, StringComparison.Ordinal);
        Assert.Contains("git diff --check", audit.AllRunScripts, StringComparison.Ordinal);

        // CI=true on Windows jobs so dev-install hooks are skipped cleanly.
        Assert.Matches(new Regex(@"^\s+CI:\s*[""']true[""']\s*$", RegexOptions.Multiline), check.RawBlock);
        Assert.Matches(new Regex(@"^\s+CI:\s*[""']true[""']\s*$", RegexOptions.Multiline), build.RawBlock);
    }

    [Fact]
    public void ReleaseWorkflow_AllThirdPartyActions_PinExact40HexCommitShaAndSyncWithCi()
    {
        ParsedWorkflow workflow = LoadReleaseWorkflow();
        string repoRoot = LocateRepositoryRoot();
        string ciText = File.ReadAllText(Path.Combine(repoRoot, ".github", "workflows", "ci.yml"));

        var allSteps = workflow.Jobs.Values.SelectMany(j => j.Steps).ToList();
        var usesSteps = allSteps.Where(s => !string.IsNullOrWhiteSpace(s.Uses)).ToList();
        Assert.NotEmpty(usesSteps);

        foreach (ParsedStep step in usesSteps)
        {
            string usesRef = step.Uses!;
            if (usesRef.StartsWith("./", StringComparison.Ordinal))
            {
                continue;
            }

            Assert.True(
                PinnedActionRefRegex.IsMatch(usesRef),
                $"Workflow action '{usesRef}' in step '{step.Name}' must pin an exact 40-character lowercase hex commit SHA.");
        }

        // Every checkout step must disable credential persistence; plan/check/build need full history/tags.
        foreach (ParsedJob job in workflow.Jobs.Values)
        {
            var checkouts = job.Steps
                .Where(s => s.Uses is not null && s.Uses.StartsWith("actions/checkout@", StringComparison.Ordinal))
                .ToList();
            Assert.NotEmpty(checkouts);

            foreach (ParsedStep checkout in checkouts)
            {
                Assert.Contains(checkout.Uses!, ciText, StringComparison.Ordinal);
                Assert.Matches(new Regex(@"^\s+persist-credentials:\s*false\s*$", RegexOptions.Multiline), checkout.RawBlock);

                if (job.Name is "plan" or "audit" or "check" or "build")
                {
                    Assert.Matches(new Regex(@"^\s+fetch-depth:\s*0\s*$", RegexOptions.Multiline), checkout.RawBlock);
                }
            }
        }

        // setup-dotnet SHA must stay in exact sync with ci.yml (used in audit, check, and build).
        var setupDotnetSteps = allSteps
            .Where(s => s.Uses is not null && s.Uses.StartsWith("actions/setup-dotnet@", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(3, setupDotnetSteps.Count);
        foreach (ParsedStep dotnetStep in setupDotnetSteps)
        {
            Assert.Contains(dotnetStep.Uses!, ciText, StringComparison.Ordinal);
            Assert.Matches(new Regex(@"^\s+global-json-file:\s*global\.json\s*$", RegexOptions.Multiline), dotnetStep.RawBlock);
        }

        // NuGet and NSIS caches must use exact pinned actions/cache SHA (and job-level env must never reference runner.*).
        Assert.DoesNotContain("NUGET_PACKAGES: ${{ runner.", File.ReadAllText(Path.Combine(repoRoot, ".github", "workflows", "release.yml")), StringComparison.Ordinal);
        Assert.DoesNotContain("NUGET_PACKAGES: ${{ runner.", ciText, StringComparison.Ordinal);
        Assert.Contains(workflow.Jobs["audit"].Steps, s => string.Equals(s.Uses, ExpectedCacheActionRef, StringComparison.Ordinal) && s.RawBlock.Contains("~/.nuget/packages", StringComparison.Ordinal));
        Assert.Contains(workflow.Jobs["check"].Steps, s => string.Equals(s.Uses, ExpectedCacheActionRef, StringComparison.Ordinal) && s.RawBlock.Contains("~/.nuget/packages", StringComparison.Ordinal));
        Assert.Contains(workflow.Jobs["check"].Steps, s => string.Equals(s.Uses, ExpectedCacheActionRef, StringComparison.Ordinal) && s.RawBlock.Contains(".tools/nsis-3.13", StringComparison.Ordinal));
        Assert.Contains(workflow.Jobs["build"].Steps, s => string.Equals(s.Uses, ExpectedCacheActionRef, StringComparison.Ordinal) && s.RawBlock.Contains("~/.nuget/packages", StringComparison.Ordinal));
        Assert.Contains(workflow.Jobs["build"].Steps, s => string.Equals(s.Uses, ExpectedCacheActionRef, StringComparison.Ordinal) && s.RawBlock.Contains(".tools/nsis-3.13", StringComparison.Ordinal));

        // Artifact upload action must use exact verified pinned commit SHA; download-artifact is forbidden.
        Assert.Contains(workflow.Jobs["build"].Steps, s => string.Equals(s.Uses, ExpectedUploadArtifactRef, StringComparison.Ordinal));
        Assert.DoesNotContain(
            usesSteps,
            s => s.Uses is not null && s.Uses.StartsWith("actions/download-artifact@", StringComparison.Ordinal));

        // Tracked .github/actions-policy.json must require SHA pinning and allowlist every third-party action used.
        string policyPath = Path.Combine(repoRoot, ".github", "actions-policy.json");
        Assert.True(File.Exists(policyPath), $"Missing Actions policy manifest: {policyPath}");
        using JsonDocument policyDoc = JsonDocument.Parse(File.ReadAllText(policyPath));
        Assert.True(policyDoc.RootElement.GetProperty("permissions").GetProperty("sha_pinning_required").GetBoolean());
        HashSet<string> allowedPatterns = policyDoc.RootElement
            .GetProperty("selectedActions")
            .GetProperty("patterns_allowed")
            .EnumerateArray()
            .Select(e => e.GetString() ?? string.Empty)
            .ToHashSet(StringComparer.Ordinal);

        foreach (ParsedStep step in usesSteps)
        {
            string usesRef = step.Uses!;
            if (usesRef.StartsWith("./", StringComparison.Ordinal))
            {
                continue;
            }

            string actionRepo = usesRef[..usesRef.IndexOf('@', StringComparison.Ordinal)];
            Assert.Contains($"{actionRepo}@*", allowedPatterns);
        }
    }

    [Fact]
    public void ReleaseWorkflow_CheckJob_MatchesQuickGateIsolationOfflineTripwireAndDocsGates()
    {
        ParsedWorkflow workflow = LoadReleaseWorkflow();
        ParsedJob check = workflow.Jobs["check"];
        string scripts = check.AllRunScripts;

        Assert.Contains("dotnet restore Spawn.sln", scripts, StringComparison.Ordinal);
        Assert.Contains("dotnet build Spawn.sln -c Release", scripts, StringComparison.Ordinal);
        Assert.Contains("dotnet test Spawn.sln -c Release --no-build", scripts, StringComparison.Ordinal);
        Assert.Contains("--vulnerable", scripts, StringComparison.Ordinal);
        Assert.Contains("--include-transitive", scripts, StringComparison.Ordinal);
        Assert.Contains("python -B scripts/package.py --fetch-nsis", scripts, StringComparison.Ordinal);

        // Temp data isolation, headless/mute flags, and offline network tripwire matching quick_gate.py.
        Assert.Contains("SPAWN_DATA_DIR", scripts, StringComparison.Ordinal);
        Assert.Contains("SPAWN_VAULT_DIR", scripts, StringComparison.Ordinal);
        Assert.Contains("SPAWN_CHANNEL", scripts, StringComparison.Ordinal);
        Assert.Contains("SPAWN_TEST_HEADLESS", scripts, StringComparison.Ordinal);
        Assert.Contains("SPAWN_HEADLESS_TEST", scripts, StringComparison.Ordinal);
        Assert.Contains("SPAWN_MUTE_AUDIO", scripts, StringComparison.Ordinal);
        Assert.Contains("http://127.0.0.1:9", scripts, StringComparison.Ordinal);
        Assert.Contains("HTTP_PROXY", scripts, StringComparison.Ordinal);
        Assert.Contains("HTTPS_PROXY", scripts, StringComparison.Ordinal);
        Assert.Contains("SPAWN_NETWORK_TRIPWIRE", scripts, StringComparison.Ordinal);
        Assert.Contains("NO_PROXY", scripts, StringComparison.Ordinal);

        // Release and packaging tooling unit tests (incl. weekly isolated NSIS reinstall runtime tests), doc governance gate, and whitespace hygiene.
        Assert.Contains("python -B scripts/test_release.py", scripts, StringComparison.Ordinal);
        Assert.Contains("SPAWN_RUN_NSIS_RUNTIME_TESTS", scripts, StringComparison.Ordinal);
        Assert.Contains("python -B scripts/test_package.py", scripts, StringComparison.Ordinal);
        Assert.Contains("python -B scripts/check_docs.py", scripts, StringComparison.Ordinal);
        Assert.Contains("git diff --check", scripts, StringComparison.Ordinal);
    }

    [Fact]
    public void ReleaseWorkflow_BuildJob_UsesPinnedNsis313IsolatesSigningSecretAndRunsInstallDrill()
    {
        ParsedWorkflow workflow = LoadReleaseWorkflow();
        ParsedJob build = workflow.Jobs["build"];

        // 1. Secret UPDATE_SIGNING_KEY_PEM must appear ONLY in the build job (with environment: release).
        Assert.DoesNotContain("UPDATE_SIGNING_KEY_PEM", workflow.HeaderText, StringComparison.Ordinal);
        foreach (ParsedJob job in workflow.Jobs.Values)
        {
            Assert.DoesNotContain("SPAWN_UPDATE_SIGNING_KEY_PEM", job.RawBlock, StringComparison.Ordinal);
            if (job.Name == "build")
            {
                Assert.Contains("secrets.UPDATE_SIGNING_KEY_PEM", job.RawBlock, StringComparison.Ordinal);
            }
            else
            {
                Assert.DoesNotContain("UPDATE_SIGNING_KEY_PEM", job.RawBlock, StringComparison.Ordinal);
                Assert.DoesNotContain("SPAWN_UPDATE_SIGNING_KEY", job.RawBlock, StringComparison.Ordinal);
            }
        }

        // 2. The installer compiler is the pinned official NSIS 3.13 zip that scripts/package.py fetches
        //    and checks by SHA-256; the workflow never points it at another makensis, and
        //    installer/spawn.nsi refuses any other NSIS version.
        string repoRoot = LocateRepositoryRoot();
        string workflowText = File.ReadAllText(Path.Combine(repoRoot, ".github", "workflows", "release.yml"));
        Assert.DoesNotContain("SPAWN_MAKENSIS_PATH", workflowText, StringComparison.Ordinal);
        Assert.DoesNotContain("SPAWN_RELEASE_PUBLISH", workflowText, StringComparison.Ordinal);
        Assert.DoesNotContain("SPAWN_UPDATE_SIGNING_KEY_PEM", workflowText, StringComparison.Ordinal);
        Assert.DoesNotContain("installer/update-signing-public.pem", workflowText, StringComparison.Ordinal);
        Assert.DoesNotContain("innosetup", workflowText, StringComparison.OrdinalIgnoreCase);
        string fetchNsisPy = File.ReadAllText(Path.Combine(repoRoot, "scripts", "fetch_nsis.py"));
        Assert.Contains($"NSIS_ZIP_URL = \"{ExpectedNsis313ZipUrl}\"", fetchNsisPy, StringComparison.Ordinal);
        Assert.Contains($"NSIS_ZIP_SHA256 = \"{ExpectedNsis313ZipSha256}\"", fetchNsisPy, StringComparison.Ordinal);
        Assert.Contains("hashlib.sha256(data).hexdigest()", fetchNsisPy, StringComparison.Ordinal);
        string packagePy = File.ReadAllText(Path.Combine(repoRoot, "scripts", "package.py"));
        Assert.Contains("import fetch_nsis", packagePy, StringComparison.Ordinal);
        Assert.Contains("fetch_nsis.fetch_pinned_nsis", packagePy, StringComparison.Ordinal);
        string nsiText = File.ReadAllText(Path.Combine(repoRoot, "installer", "spawn.nsi"));
        Assert.Contains("!if \"${NSIS_VERSION}\" != \"v3.13\"", nsiText, StringComparison.Ordinal);

        // 3. Signing step: writes secret to RUNNER_TEMP random file, runs release.py --build, cleans up in finally, never echoes key.
        ParsedStep signStep = Assert.Single(
            build.Steps,
            s => s.RawBlock.Contains("secrets.UPDATE_SIGNING_KEY_PEM", StringComparison.Ordinal));
        string signRun = signStep.Run ?? string.Empty;
        Assert.Contains("RUNNER_TEMP", signRun, StringComparison.Ordinal);
        Assert.Contains("SPAWN_UPDATE_SIGNING_KEY", signRun, StringComparison.Ordinal);
        Assert.Contains("python -B scripts/release.py --build --version", signRun, StringComparison.Ordinal);
        Assert.Contains("try {", signRun, StringComparison.Ordinal);
        Assert.Contains("} finally {", signRun, StringComparison.Ordinal);
        Assert.Contains("Remove-Item", signRun, StringComparison.Ordinal);
        Assert.Contains("-Force", signRun, StringComparison.Ordinal);
        Assert.DoesNotMatch(
            new Regex(@"(?:Write-Host|Write-Output|\becho\b)[^\r\n]*(?:SIGNING_KEY|keyFile|\.pem)", RegexOptions.IgnoreCase),
            signRun);

        // The NSIS download happens in its own step, before the signing key is written.
        var buildSteps = build.Steps.ToList();
        int fetchIndex = buildSteps.FindIndex(
            s => (s.Run ?? string.Empty).Contains("python -B scripts/package.py --fetch-nsis", StringComparison.Ordinal));
        Assert.True(fetchIndex >= 0, "release build job must fetch the pinned NSIS in its own step");
        Assert.True(fetchIndex < buildSteps.IndexOf(signStep), "NSIS must be fetched before the signing step");
        Assert.DoesNotContain("SPAWN_UPDATE_SIGNING_KEY", buildSteps[fetchIndex].RawBlock, StringComparison.Ordinal);

        // 4. Isolated spawn-test install drill.
        Assert.Contains("python -B scripts/release.py --drill-install --version", build.AllRunScripts, StringComparison.Ordinal);

        // 5. Upload artifact step pins retention-days: 7, if-no-files-found: error, overwrite: true, and all 8 dist/spawn files.
        ParsedStep uploadStep = Assert.Single(
            build.Steps,
            s => string.Equals(s.Uses, ExpectedUploadArtifactRef, StringComparison.Ordinal));
        Assert.Matches(new Regex(@"^\s+retention-days:\s*7\s*$", RegexOptions.Multiline), uploadStep.RawBlock);
        Assert.Matches(new Regex(@"^\s+if-no-files-found:\s*error\s*$", RegexOptions.Multiline), uploadStep.RawBlock);
        Assert.Matches(new Regex(@"^\s+overwrite:\s*true\s*$", RegexOptions.Multiline), uploadStep.RawBlock);

        string[] expectedBundleFragments =
        [
            "dist/spawn/spawn-setup-",
            "dist/spawn/spawn-symbols-",
            "dist/spawn/update-windows-x64.json",
            "dist/spawn/update-windows-x64.json.sig",
            "dist/spawn/VERSION.txt",
            "dist/spawn/THIRD-PARTY-NOTICES.txt",
            "dist/spawn/notes.md",
            "dist/spawn/SHA256SUMS",
        ];
        foreach (string fragment in expectedBundleFragments)
        {
            Assert.Contains(fragment, uploadStep.RawBlock, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ReleaseWorkflow_ReadOnlyBuildCheck_ForbidsPublishJobDownloadArtifactAndReleaseCreation()
    {
        ParsedWorkflow workflow = LoadReleaseWorkflow();
        string repoRoot = LocateRepositoryRoot();
        string workflowText = File.ReadAllText(Path.Combine(repoRoot, ".github", "workflows", "release.yml"));

        Assert.DoesNotContain("publish", workflow.Jobs.Keys);
        Assert.DoesNotContain("actions/download-artifact", workflowText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("gh release", workflowText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("RELEASE_PUBLISH", workflowText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("contents: write", workflowText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("write-all", workflowText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("needs.plan.outputs.release", workflowText, StringComparison.Ordinal);
        Assert.DoesNotContain("inputs.publish", workflowText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CiWorkflow_NsisCompileCheckAndActionPinning_EnforcesCacheFetchWxAndNoInstall()
    {
        ParsedWorkflow ci = LoadWorkflow(".github", "workflows", "ci.yml");
        string repoRoot = LocateRepositoryRoot();

        Assert.Equal(["repository-quality"], ci.Jobs.Keys.ToArray());
        ParsedJob job = ci.Jobs["repository-quality"];

        // 1. Every third-party action in ci.yml must pin a 40-hex SHA and be allowlisted in .github/actions-policy.json.
        string policyPath = Path.Combine(repoRoot, ".github", "actions-policy.json");
        Assert.True(File.Exists(policyPath), $"Missing Actions policy manifest: {policyPath}");
        using JsonDocument policyDoc = JsonDocument.Parse(File.ReadAllText(policyPath));
        Assert.True(policyDoc.RootElement.GetProperty("permissions").GetProperty("sha_pinning_required").GetBoolean());
        HashSet<string> allowedPatterns = policyDoc.RootElement
            .GetProperty("selectedActions")
            .GetProperty("patterns_allowed")
            .EnumerateArray()
            .Select(e => e.GetString() ?? string.Empty)
            .ToHashSet(StringComparer.Ordinal);

        var usesSteps = job.Steps.Where(s => !string.IsNullOrWhiteSpace(s.Uses)).ToList();
        Assert.NotEmpty(usesSteps);
        foreach (ParsedStep step in usesSteps)
        {
            string usesRef = step.Uses!;
            if (usesRef.StartsWith("./", StringComparison.Ordinal))
            {
                continue;
            }

            Assert.True(
                PinnedActionRefRegex.IsMatch(usesRef),
                $"CI workflow action '{usesRef}' in step '{step.Name}' must pin an exact 40-character lowercase hex commit SHA.");
            string actionRepo = usesRef[..usesRef.IndexOf('@', StringComparison.Ordinal)];
            Assert.Contains($"{actionRepo}@*", allowedPatterns);
        }

        // 1b. No workflow-level paths/paths-ignore filter under on: so repository-quality always reports for main-protection.
        string ciOnBlock = ci.GetTopLevelBlock("on");
        Assert.DoesNotContain("paths:", ciOnBlock, StringComparison.Ordinal);
        Assert.DoesNotContain("paths-ignore:", ciOnBlock, StringComparison.Ordinal);

        // 2. Docs-only in-job scope detection runs before check_docs.py (which always runs), NuGet cache runs before
        //    dotnet restore, and NSIS compile-only check steps (actions/cache -> --fetch-nsis -> --check-nsis) run
        //    strictly AFTER dotnet test so CI never executes the installer inside unit tests.
        var steps = job.Steps.ToList();
        int scopeIndex = steps.FindIndex(
            s => s.RawBlock.Contains("id: scope", StringComparison.Ordinal)
                && (s.Run ?? string.Empty).Contains("python -B scripts/quick_gate.py --ci-scope", StringComparison.Ordinal));
        int checkDocsIndex = steps.FindIndex(
            s => (s.Run ?? string.Empty).Contains("python -B scripts/check_docs.py", StringComparison.Ordinal));
        int nugetCacheIndex = steps.FindIndex(
            s => string.Equals(s.Uses, ExpectedCacheActionRef, StringComparison.Ordinal)
                && s.RawBlock.Contains("~/.nuget/packages", StringComparison.Ordinal));
        int restoreIndex = steps.FindIndex(
            s => (s.Run ?? string.Empty).Contains("dotnet restore Spawn.sln", StringComparison.Ordinal));
        int dotnetTestIndex = steps.FindIndex(
            s => (s.Run ?? string.Empty).Contains("dotnet test Spawn.sln", StringComparison.Ordinal));
        int nsisCacheIndex = steps.FindIndex(
            s => string.Equals(s.Uses, ExpectedCacheActionRef, StringComparison.Ordinal)
                && s.RawBlock.Contains(".tools/nsis-3.13", StringComparison.Ordinal));
        int fetchIndex = steps.FindIndex(
            s => (s.Run ?? string.Empty).Contains("python -B scripts/package.py --fetch-nsis", StringComparison.Ordinal));
        int checkNsisIndex = steps.FindIndex(
            s => (s.Run ?? string.Empty).Contains("python -B scripts/package.py --check-nsis", StringComparison.Ordinal));

        Assert.True(scopeIndex >= 0, "CI repository-quality must include an in-job docs-only scope detector.");
        Assert.True(checkDocsIndex > scopeIndex, "CI must run check_docs.py unconditionally after scope detection.");
        Assert.DoesNotContain("docs_only", steps[checkDocsIndex].RawBlock, StringComparison.Ordinal);
        Assert.True(nugetCacheIndex >= 0 && nugetCacheIndex < restoreIndex, $"CI must cache NuGet packages via {ExpectedCacheActionRef} before dotnet restore.");
        Assert.True(dotnetTestIndex >= 0, "CI repository-quality must run dotnet test.");
        Assert.Contains("--filter \"Category!=Installer\"", steps[dotnetTestIndex].Run ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("--verbosity minimal", steps[dotnetTestIndex].Run ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("--blame-hang-timeout", steps[dotnetTestIndex].Run ?? string.Empty, StringComparison.Ordinal);
        Assert.True(nsisCacheIndex >= 0, $"CI repository-quality must cache pinned NSIS 3.13 via {ExpectedCacheActionRef}.");
        Assert.True(fetchIndex >= 0, "CI repository-quality must fetch pinned NSIS via `python -B scripts/package.py --fetch-nsis`.");
        Assert.True(checkNsisIndex >= 0, "CI repository-quality must compile-check installer/spawn.nsi via `python -B scripts/package.py --check-nsis`.");
        Assert.True(
            dotnetTestIndex < nsisCacheIndex && nsisCacheIndex < fetchIndex && fetchIndex < checkNsisIndex,
            "CI must run NSIS cache -> --fetch-nsis -> --check-nsis strictly after dotnet test so unit tests never run an installer in CI.");

        ParsedStep cacheStep = steps[nsisCacheIndex];
        Assert.Matches(new Regex(@"^\s+path:\s*\.tools/nsis-3\.13\s*$", RegexOptions.Multiline), cacheStep.RawBlock);
        Assert.Contains(ExpectedNsis313ZipSha256, cacheStep.RawBlock, StringComparison.Ordinal);

        // 3. CI must never execute any installer (--install, --install-dev, --drill-install) or override makensis.
        string allScripts = job.AllRunScripts;
        Assert.DoesNotContain("--install", allScripts, StringComparison.Ordinal);
        Assert.DoesNotContain("--drill-install", allScripts, StringComparison.Ordinal);
        Assert.DoesNotContain("SPAWN_MAKENSIS_PATH", job.RawBlock, StringComparison.Ordinal);

        // 4. scripts/package.py must enforce -WX during NSIS compilation.
        string packagePy = File.ReadAllText(Path.Combine(repoRoot, "scripts", "package.py"));
        Assert.Contains("\"-WX\"", packagePy, StringComparison.Ordinal);
        Assert.Contains("--check-nsis", packagePy, StringComparison.Ordinal);
    }

    [Fact]
    public void PullRequestTemplate_UsesPlainBulletsWithoutTasklistCheckboxes()
    {
        string repoRoot = LocateRepositoryRoot();
        string templatePath = Path.Combine(repoRoot, ".github", "PULL_REQUEST_TEMPLATE.md");
        Assert.True(File.Exists(templatePath), $"Missing PR template: {templatePath}");

        byte[] raw = File.ReadAllBytes(templatePath);
        Assert.False(raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF, "PULL_REQUEST_TEMPLATE.md must be UTF-8 without BOM.");
        string text = Encoding.UTF8.GetString(raw);
        Assert.DoesNotContain("\r\n", text, StringComparison.Ordinal);
        Assert.DoesNotMatch(new Regex(@"^\s*-\s*\[[ xX]\]", RegexOptions.Multiline), text);
        Assert.Contains("python -B scripts/quick_gate.py", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ReleaseWorkflow_Parser_HandlesBlockScalarsAndDetectsTamperedTriggersOrUnpinnedUses()
    {
        const string tamperedYaml = """
            name: Tampered
            on:
              push:
                branches: [main]
              schedule:
                - cron: "0 0 * * 1"
            permissions: {}
            jobs:
              plan:
                runs-on: ubuntu-24.04
                permissions:
                  contents: write
                steps:
                  - name: Bad unpinned checkout
                    uses: actions/checkout@v7
                  - name: Script with fake YAML lines inside block scalar
                    run: |
                      uses: fake/not-a-step@v1
                      push:
                        branches: [ignored]
            """;

        ParsedWorkflow parsed = ParseWorkflow(tamperedYaml);
        Assert.Contains("push", parsed.TriggerKeys);
        Assert.Single(parsed.Jobs);
        Assert.Equal("write", parsed.Jobs["plan"].Permissions["contents"]);
        Assert.Equal(2, parsed.Jobs["plan"].Steps.Count);
        Assert.Equal("actions/checkout@v7", parsed.Jobs["plan"].Steps[0].Uses);
        Assert.DoesNotMatch(PinnedActionRefRegex, parsed.Jobs["plan"].Steps[0].Uses!);
        Assert.Null(parsed.Jobs["plan"].Steps[1].Uses);
    }

    private static ParsedWorkflow LoadReleaseWorkflow() =>
        LoadWorkflow(".github", "workflows", "release.yml");

    private static ParsedWorkflow LoadWorkflow(params string[] relativeSegments)
    {
        string repoRoot = LocateRepositoryRoot();
        string workflowPath = Path.Combine([repoRoot, ..relativeSegments]);
        string displayPath = string.Join('/', relativeSegments);
        Assert.True(File.Exists(workflowPath), $"Missing workflow file: {workflowPath}");

        byte[] rawBytes = File.ReadAllBytes(workflowPath);
        Assert.False(
            rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF,
            $"{displayPath} must be UTF-8 without BOM.");

        string text = Encoding.UTF8.GetString(rawBytes);
        Assert.DoesNotContain("\t", text, StringComparison.Ordinal);

        return ParseWorkflow(text);
    }

    private static string LocateRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Spawn.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root containing Spawn.sln.");
    }

    private static ParsedWorkflow ParseWorkflow(string yamlText)
    {
        string[] lines = yamlText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var topLevelBlocks = new Dictionary<string, string>(StringComparer.Ordinal);
        var headerLines = new List<string>();
        bool seenJobs = false;

        int i = 0;
        while (i < lines.Length)
        {
            string line = lines[i];
            if (!seenJobs)
            {
                headerLines.Add(line);
            }

            if (TryMatchKeyAtIndent(line, 0, out string topKey, out _))
            {
                if (topKey == "jobs")
                {
                    seenJobs = true;
                    headerLines.RemoveAt(headerLines.Count - 1);
                }

                int start = i;
                i = SkipBlock(lines, i, parentIndent: 0);
                topLevelBlocks[topKey] = string.Join('\n', lines[start..i]);
            }
            else
            {
                i++;
            }
        }

        // Parse trigger keys directly under `on:` (indent 2).
        var triggerKeys = new HashSet<string>(StringComparer.Ordinal);
        if (topLevelBlocks.TryGetValue("on", out string? onBlock))
        {
            string[] onLines = onBlock.Split('\n');
            int j = 1;
            while (j < onLines.Length)
            {
                if (TryMatchKeyAtIndent(onLines[j], 2, out string trigKey, out _))
                {
                    triggerKeys.Add(trigKey);
                    j = SkipBlock(onLines, j, parentIndent: 2);
                }
                else
                {
                    j++;
                }
            }
        }

        // Parse jobs directly under `jobs:` (indent 2).
        var jobs = new Dictionary<string, ParsedJob>(StringComparer.Ordinal);
        if (topLevelBlocks.TryGetValue("jobs", out string? jobsBlock))
        {
            string[] jobLines = jobsBlock.Split('\n');
            int j = 1;
            while (j < jobLines.Length)
            {
                if (TryMatchKeyAtIndent(jobLines[j], 2, out string jobName, out _))
                {
                    int start = j;
                    j = SkipBlock(jobLines, j, parentIndent: 2);
                    string rawJobBlock = string.Join('\n', jobLines[start..j]);
                    jobs[jobName] = ParseJob(jobName, jobLines[start..j], rawJobBlock);
                }
                else
                {
                    j++;
                }
            }
        }

        return new ParsedWorkflow(
            string.Join('\n', headerLines),
            topLevelBlocks,
            triggerKeys,
            jobs);
    }

    private static ParsedJob ParseJob(string jobName, string[] jobLines, string rawJobBlock)
    {
        string runsOn = string.Empty;
        string? ifCondition = null;
        string? environment = null;
        var needs = new List<string>();
        var permissions = new Dictionary<string, string>(StringComparer.Ordinal);
        var steps = new List<ParsedStep>();

        int i = 1;
        while (i < jobLines.Length)
        {
            if (!TryMatchKeyAtIndent(jobLines[i], 4, out string key, out string inlineVal))
            {
                i++;
                continue;
            }

            int start = i;
            i = SkipBlock(jobLines, i, parentIndent: 4);
            string[] propLines = jobLines[start..i];

            switch (key)
            {
                case "runs-on":
                    runsOn = StripYamlQuotes(StripInlineComment(inlineVal));
                    break;
                case "if":
                    ifCondition = StripInlineComment(inlineVal);
                    break;
                case "environment":
                    environment = ParseEnvironmentName(propLines, inlineVal);
                    break;
                case "needs":
                    needs.AddRange(ParseNeeds(propLines, inlineVal));
                    break;
                case "permissions":
                    foreach (var kv in ParsePermissions(propLines, inlineVal))
                    {
                        permissions[kv.Key] = kv.Value;
                    }

                    break;
                case "steps":
                    steps.AddRange(ParseSteps(propLines));
                    break;
            }
        }

        return new ParsedJob(jobName, rawJobBlock, runsOn, ifCondition, environment, needs, permissions, steps);
    }

    private static string ParseEnvironmentName(string[] propLines, string inlineVal)
    {
        string cleaned = StripYamlQuotes(StripInlineComment(inlineVal));
        if (!string.IsNullOrEmpty(cleaned))
        {
            return cleaned;
        }

        for (int k = 1; k < propLines.Length; k++)
        {
            if (TryMatchKeyAtIndent(propLines[k], 6, out string subKey, out string subVal) && subKey == "name")
            {
                return StripYamlQuotes(StripInlineComment(subVal));
            }
        }

        return string.Empty;
    }

    private static List<string> ParseNeeds(string[] propLines, string inlineVal)
    {
        var result = new List<string>();
        string cleaned = StripInlineComment(inlineVal);
        if (!string.IsNullOrEmpty(cleaned))
        {
            if (cleaned.StartsWith('[') && cleaned.EndsWith(']'))
            {
                foreach (string item in cleaned[1..^1].Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    string name = StripYamlQuotes(item.Trim());
                    if (!string.IsNullOrEmpty(name))
                    {
                        result.Add(name);
                    }
                }
            }
            else
            {
                result.Add(StripYamlQuotes(cleaned));
            }

            return result;
        }

        for (int k = 1; k < propLines.Length; k++)
        {
            Match m = Regex.Match(propLines[k], @"^\s+-\s+(.+?)\s*$");
            if (m.Success)
            {
                result.Add(StripYamlQuotes(StripInlineComment(m.Groups[1].Value)));
            }
        }

        return result;
    }

    private static Dictionary<string, string> ParsePermissions(string[] propLines, string inlineVal)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        string cleaned = StripInlineComment(inlineVal);
        if (!string.IsNullOrEmpty(cleaned))
        {
            if (cleaned == "{}")
            {
                return result;
            }

            if (cleaned.StartsWith('{') && cleaned.EndsWith('}'))
            {
                foreach (string entry in cleaned[1..^1].Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    string[] parts = entry.Split(':', 2);
                    if (parts.Length == 2)
                    {
                        result[parts[0].Trim()] = StripYamlQuotes(parts[1].Trim());
                    }
                }
            }
            else
            {
                result["*"] = StripYamlQuotes(cleaned);
            }

            return result;
        }

        for (int k = 1; k < propLines.Length; k++)
        {
            if (TryMatchKeyAtIndent(propLines[k], 6, out string scope, out string level))
            {
                result[scope] = StripYamlQuotes(StripInlineComment(level));
            }
        }

        return result;
    }

    private static List<ParsedStep> ParseSteps(string[] stepsPropLines)
    {
        var stepBlocks = new List<List<string>>();
        List<string>? current = null;

        int i = 1;
        while (i < stepsPropLines.Length)
        {
            string line = stepsPropLines[i];
            if (Regex.IsMatch(line, @"^ {6}-\s"))
            {
                current = [line];
                stepBlocks.Add(current);
                i++;
                continue;
            }

            if (current is not null)
            {
                current.Add(line);
            }

            i++;
        }

        var parsed = new List<ParsedStep>();
        foreach (List<string> block in stepBlocks)
        {
            string stepName = string.Empty;
            string? uses = null;
            string? run = null;

            int k = 0;
            while (k < block.Count)
            {
                string line = block[k];
                string normalized = k == 0 && Regex.IsMatch(line, @"^ {6}-\s")
                    ? "        " + line[8..]
                    : line;

                if (TryMatchKeyAtIndent(normalized, 8, out string key, out string val))
                {
                    if (key == "name")
                    {
                        stepName = StripYamlQuotes(StripInlineComment(val));
                        k++;
                        continue;
                    }

                    if (key == "uses")
                    {
                        uses = StripYamlQuotes(StripInlineComment(val));
                        k++;
                        continue;
                    }

                    if (key == "run")
                    {
                        string trimmedVal = val.Trim();
                        if (trimmedVal.StartsWith('|') || trimmedVal.StartsWith('>'))
                        {
                            var runLines = new List<string>();
                            k++;
                            while (k < block.Count)
                            {
                                string next = block[k];
                                if (string.IsNullOrWhiteSpace(next))
                                {
                                    runLines.Add(string.Empty);
                                    k++;
                                    continue;
                                }

                                if (CountLeadingSpaces(next) <= 8)
                                {
                                    break;
                                }

                                runLines.Add(next);
                                k++;
                            }

                            run = string.Join('\n', runLines);
                            continue;
                        }

                        run = StripYamlQuotes(trimmedVal);
                        k++;
                        continue;
                    }

                    // Skip nested block scalars or maps under other step properties (with, env, etc.)
                    k = SkipStepSubBlock(block, k, propertyIndent: 8);
                    continue;
                }

                k++;
            }

            parsed.Add(new ParsedStep(stepName, uses, run, string.Join('\n', block)));
        }

        return parsed;
    }

    private static int SkipStepSubBlock(List<string> block, int startIndex, int propertyIndent)
    {
        string firstLine = block[startIndex];
        string trimmed = firstLine.TrimEnd();
        bool isBlockScalar = Regex.IsMatch(trimmed, @":\s*[|>][+-]?\d*\s*$");
        int k = startIndex + 1;

        while (k < block.Count)
        {
            string line = block[k];
            if (string.IsNullOrWhiteSpace(line))
            {
                k++;
                continue;
            }

            int indent = CountLeadingSpaces(line);
            if (!isBlockScalar && line.TrimStart().StartsWith('#'))
            {
                k++;
                continue;
            }

            if (indent <= propertyIndent)
            {
                break;
            }

            k++;
        }

        return k;
    }

    private static string ExtractNestedMappingBlock(string blockText, string targetKey, int parentIndent)
    {
        string[] lines = blockText.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            if (TryMatchKeyAtIndent(lines[i], parentIndent + 2, out string key, out _) && key == targetKey)
            {
                int end = SkipBlock(lines, i, parentIndent + 2);
                return string.Join('\n', lines[i..end]);
            }
        }

        throw new Xunit.Sdk.XunitException($"Expected YAML mapping key '{targetKey}' at indent {parentIndent + 2}.");
    }

    private static int SkipBlock(string[] lines, int startIndex, int parentIndent)
    {
        int i = startIndex + 1;
        bool inScalar = IsBlockScalarHeader(lines[startIndex]);
        int scalarBaseIndent = parentIndent;

        while (i < lines.Length)
        {
            string line = lines[i];
            if (string.IsNullOrWhiteSpace(line))
            {
                i++;
                continue;
            }

            int indent = CountLeadingSpaces(line);
            if (inScalar)
            {
                if (indent <= scalarBaseIndent)
                {
                    inScalar = false;
                }
                else
                {
                    i++;
                    continue;
                }
            }

            if (line.TrimStart().StartsWith('#'))
            {
                if (indent <= parentIndent)
                {
                    break;
                }

                i++;
                continue;
            }

            if (indent <= parentIndent)
            {
                break;
            }

            if (IsBlockScalarHeader(line))
            {
                inScalar = true;
                scalarBaseIndent = indent;
            }

            i++;
        }

        return i;
    }

    private static bool IsBlockScalarHeader(string line)
    {
        string trimmed = line.TrimStart();
        if (trimmed.StartsWith('#'))
        {
            return false;
        }

        return Regex.IsMatch(line.TrimEnd(), @":\s*[|>][+-]?\d*\s*(?:#.*)?$");
    }

    private static bool TryMatchKeyAtIndent(string line, int expectedIndent, out string key, out string value)
    {
        key = string.Empty;
        value = string.Empty;

        if (string.IsNullOrWhiteSpace(line))
        {
            return false;
        }

        int indent = CountLeadingSpaces(line);
        if (indent != expectedIndent)
        {
            return false;
        }

        string trimmed = line[indent..];
        if (trimmed.StartsWith('#') || trimmed.StartsWith('-'))
        {
            return false;
        }

        int colonIdx = trimmed.IndexOf(':');
        if (colonIdx <= 0)
        {
            return false;
        }

        string candidateKey = trimmed[..colonIdx].Trim();
        if (!Regex.IsMatch(candidateKey, @"^[A-Za-z0-9_.-]+$"))
        {
            return false;
        }

        // Require colon to be end-of-line or followed by whitespace (avoid matching URLs or expressions).
        if (colonIdx + 1 < trimmed.Length && !char.IsWhiteSpace(trimmed[colonIdx + 1]))
        {
            return false;
        }

        key = candidateKey;
        value = colonIdx + 1 < trimmed.Length ? trimmed[(colonIdx + 1)..].Trim() : string.Empty;
        return true;
    }

    private static int CountLeadingSpaces(string line)
    {
        int count = 0;
        while (count < line.Length && line[count] == ' ')
        {
            count++;
        }

        return count;
    }

    private static string StripInlineComment(string value)
    {
        bool inSingle = false;
        bool inDouble = false;

        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c == '\'' && !inDouble)
            {
                inSingle = !inSingle;
            }
            else if (c == '"' && !inSingle)
            {
                inDouble = !inDouble;
            }
            else if (c == '#' && !inSingle && !inDouble && (i == 0 || char.IsWhiteSpace(value[i - 1])))
            {
                return value[..i].Trim();
            }
        }

        return value.Trim();
    }

    private static string StripYamlQuotes(string value)
    {
        if (value.Length >= 2
            && ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
        {
            return value[1..^1];
        }

        return value;
    }

    private sealed record ParsedWorkflow(
        string HeaderText,
        Dictionary<string, string> TopLevelBlocks,
        HashSet<string> TriggerKeys,
        Dictionary<string, ParsedJob> Jobs)
    {
        public string GetTopLevelBlock(string key)
        {
            Assert.True(TopLevelBlocks.TryGetValue(key, out string? block), $"Missing top-level YAML key '{key}'.");
            return block!;
        }
    }

    private sealed record ParsedJob(
        string Name,
        string RawBlock,
        string RunsOn,
        string? IfCondition,
        string? Environment,
        IReadOnlyList<string> Needs,
        IReadOnlyDictionary<string, string> Permissions,
        IReadOnlyList<ParsedStep> Steps)
    {
        public string AllRunScripts =>
            string.Join("\n\n", Steps.Where(s => !string.IsNullOrWhiteSpace(s.Run)).Select(s => s.Run));
    }

    private sealed record ParsedStep(
        string Name,
        string? Uses,
        string? Run,
        string RawBlock);
}
