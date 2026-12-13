using Xunit;

namespace Spawn.Core.UnitTests;

public sealed class SpawnPathsPortableTests
{
    [Fact]
    public void PortableMarker_RoutesDataAndVaultUnderAppRootData_BypassingLocalAppData()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"spawn-portable-test-{Guid.NewGuid():N}");
        string appRoot = Path.Combine(tempRoot, "portable-app");
        Directory.CreateDirectory(appRoot);
        File.WriteAllText(Path.Combine(appRoot, SpawnPaths.PortableMarkerFileName), string.Empty);

        string? prevDataDir = Environment.GetEnvironmentVariable(SpawnPaths.DataDirEnvVar);
        string? prevVaultDir = Environment.GetEnvironmentVariable(SpawnPaths.VaultDirEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(SpawnPaths.DataDirEnvVar, null);
            Environment.SetEnvironmentVariable(SpawnPaths.VaultDirEnvVar, null);

            var paths = SpawnPaths.Resolve(isProduction: true, appRootHint: appRoot);

            string expectedData = Path.GetFullPath(Path.Combine(appRoot, "data"));
            string expectedVault = Path.GetFullPath(Path.Combine(expectedData, "vault"));
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

            Assert.True(paths.IsPortableMode);
            Assert.True(paths.IsIsolatedOverride);
            Assert.Equal(expectedData, paths.DataRoot, StringComparer.OrdinalIgnoreCase);
            Assert.Equal(expectedVault, paths.VaultDirectory, StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                string defaultProdRoot = Path.GetFullPath(Path.Combine(localAppData, "spawn"));
                string defaultDevRoot = Path.GetFullPath(Path.Combine(localAppData, "spawn-dev"));
                Assert.False(
                    paths.DataRoot.StartsWith(defaultProdRoot, StringComparison.OrdinalIgnoreCase),
                    $"Portable DataRoot '{paths.DataRoot}' must bypass standard production dir '{defaultProdRoot}'.");
                Assert.False(
                    paths.DataRoot.StartsWith(defaultDevRoot, StringComparison.OrdinalIgnoreCase),
                    $"Portable DataRoot '{paths.DataRoot}' must bypass standard dev dir '{defaultDevRoot}'.");
            }

            paths.EnsureDirectoriesExist();
            Assert.True(Directory.Exists(paths.DbDirectory));
            Assert.True(Directory.Exists(paths.ConfigDirectory));
            Assert.True(Directory.Exists(paths.VaultDirectory));
        }
        finally
        {
            Environment.SetEnvironmentVariable(SpawnPaths.DataDirEnvVar, prevDataDir);
            Environment.SetEnvironmentVariable(SpawnPaths.VaultDirEnvVar, prevVaultDir);
            TryDeleteDir(tempRoot);
        }
    }

    [Fact]
    public void PortablePathPrecedence_ExplicitAndEnvOverridePortableMarker_AndDistinctPortableDirsIsolateIpc()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"spawn-portable-prio-{Guid.NewGuid():N}");
        string appRootA = Path.Combine(tempRoot, "app-a");
        string appRootB = Path.Combine(tempRoot, "app-b");
        string envData = Path.Combine(tempRoot, "env-data");
        string explicitData = Path.Combine(tempRoot, "explicit-data");
        Directory.CreateDirectory(appRootA);
        Directory.CreateDirectory(appRootB);
        File.WriteAllText(Path.Combine(appRootA, SpawnPaths.PortableMarkerFileName), string.Empty);
        File.WriteAllText(Path.Combine(appRootB, SpawnPaths.PortableMarkerFileName), string.Empty);

        string? prevDataDir = Environment.GetEnvironmentVariable(SpawnPaths.DataDirEnvVar);
        try
        {
            // 1. Explicit constructor override beats SPAWN_DATA_DIR and .spawn-portable.
            Environment.SetEnvironmentVariable(SpawnPaths.DataDirEnvVar, envData);
            var explicitPaths = new SpawnPaths(explicitDataDir: explicitData, appRootHint: appRootA);
            Assert.False(explicitPaths.IsPortableMode);
            Assert.Equal(Path.GetFullPath(explicitData), explicitPaths.DataRoot, StringComparer.OrdinalIgnoreCase);

            // 2. SPAWN_DATA_DIR beats .spawn-portable.
            var envPaths = new SpawnPaths(appRootHint: appRootA);
            Assert.False(envPaths.IsPortableMode);
            Assert.Equal(Path.GetFullPath(envData), envPaths.DataRoot, StringComparer.OrdinalIgnoreCase);

            // 3. Without explicit/env overrides, two portable directories resolve independently with distinct IPC pipe names.
            Environment.SetEnvironmentVariable(SpawnPaths.DataDirEnvVar, null);
            var portableA = new SpawnPaths(appRootHint: appRootA);
            var portableB = new SpawnPaths(appRootHint: appRootB);
            Assert.True(portableA.IsPortableMode);
            Assert.True(portableB.IsPortableMode);
            Assert.NotEqual(portableA.DataRoot, portableB.DataRoot);
            Assert.NotEqual(portableA.OverlayPipeName, portableB.OverlayPipeName);
            Assert.NotEqual(portableA.TrainerPipeNamePrefix, portableB.TrainerPipeNamePrefix);

            // 4. Without marker file, falls back to standard non-portable mode.
            File.Delete(Path.Combine(appRootB, SpawnPaths.PortableMarkerFileName));
            var nonPortable = new SpawnPaths(appRootHint: appRootB);
            Assert.False(nonPortable.IsPortableMode);
        }
        finally
        {
            Environment.SetEnvironmentVariable(SpawnPaths.DataDirEnvVar, prevDataDir);
            TryDeleteDir(tempRoot);
        }
    }

    private static void TryDeleteDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }
}
