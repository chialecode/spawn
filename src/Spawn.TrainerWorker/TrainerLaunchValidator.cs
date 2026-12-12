using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using Spawn.Contracts;

namespace Spawn.TrainerWorker;

/// <summary>
/// Result of validating a <see cref="TrainerLaunchRequest"/> against the Worker command whitelist.
/// </summary>
internal sealed record ValidatedTrainerLaunchTarget(
    bool Succeeded,
    string? ExecutableFullPath = null,
    string? WorkingDirectory = null,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    TrainerArtifactKind ArtifactKind = TrainerArtifactKind.Executable,
    string? PinnedTableFullPath = null);

/// <summary>
/// Defense-in-depth Worker command whitelist: ensures target executables and working directories reside strictly
/// inside <c>SandboxRoot</c> without symlink/junction escape, and recomputes local SHA-256 to match Host's pinned digest.
/// </summary>
internal static class TrainerLaunchValidator
{
    public static ValidatedTrainerLaunchTarget Validate(TrainerLaunchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.SessionId))
        {
            return Fail("INVALID_SESSION_ID", "SessionId must not be empty.");
        }

        if (string.IsNullOrWhiteSpace(request.SandboxRoot) || !Path.IsPathFullyQualified(request.SandboxRoot.Trim()))
        {
            return Fail("INVALID_SANDBOX_ROOT", "SandboxRoot must be a fully qualified directory path.");
        }

        string normalizedSandboxRoot;
        try
        {
            normalizedSandboxRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.SandboxRoot.Trim()));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Fail("INVALID_SANDBOX_ROOT", $"Malformed SandboxRoot: {ex.Message}");
        }

        string? rootAnchor = Path.GetPathRoot(normalizedSandboxRoot);
        if (string.IsNullOrWhiteSpace(rootAnchor)
            || string.Equals(
                Path.TrimEndingDirectorySeparator(rootAnchor),
                normalizedSandboxRoot,
                StringComparison.OrdinalIgnoreCase))
        {
            return Fail("INVALID_SANDBOX_ROOT", "SandboxRoot cannot be a filesystem drive root.");
        }

        if (!Directory.Exists(normalizedSandboxRoot))
        {
            return Fail("SANDBOX_ROOT_MISSING", $"SandboxRoot directory does not exist: {normalizedSandboxRoot}");
        }

        if (IsReparsePoint(normalizedSandboxRoot))
        {
            return Fail("SANDBOX_REPARSE_REJECTED", "SandboxRoot cannot be a symlink or directory junction.");
        }

        if (string.IsNullOrWhiteSpace(request.SandboxRelativePath))
        {
            return Fail("INVALID_RELATIVE_PATH", "SandboxRelativePath must not be empty.");
        }

        string rawRel = request.SandboxRelativePath.Trim();
        if (Path.IsPathRooted(rawRel) || rawRel.StartsWith(@"\\", StringComparison.Ordinal) || rawRel.Contains(':', StringComparison.Ordinal))
        {
            return Fail("PATH_OUTSIDE_SANDBOX", "SandboxRelativePath must be a strictly relative path without drive or UNC prefixes.");
        }

        string[] segments = rawRel.Split(['\\', '/'], StringSplitOptions.None);
        if (segments.Any(static s => string.IsNullOrWhiteSpace(s) || s is "." or ".."))
        {
            return Fail("PATH_TRAVERSAL_REJECTED", "SandboxRelativePath contains empty or relative traversal segments.");
        }

        string fullExePath;
        try
        {
            fullExePath = Path.GetFullPath(Path.Combine(normalizedSandboxRoot, rawRel));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Fail("INVALID_RELATIVE_PATH", $"Unable to resolve SandboxRelativePath: {ex.Message}");
        }

        if (!IsStrictlyInsideRoot(fullExePath, normalizedSandboxRoot))
        {
            return Fail("PATH_OUTSIDE_SANDBOX", "Resolved target path escapes SandboxRoot.");
        }

        bool isCheatEngineMode = request.ArtifactKind is TrainerArtifactKind.CheatTable or TrainerArtifactKind.CheatEngineTrainer;
        if (isCheatEngineMode)
        {
            string expectedTableExt = request.ArtifactKind == TrainerArtifactKind.CheatTable ? ".ct" : ".cetrainer";
            if (!string.Equals(Path.GetExtension(fullExePath), expectedTableExt, StringComparison.OrdinalIgnoreCase))
            {
                return Fail(
                    "INVALID_TABLE_EXTENSION",
                    $"Cheat Engine Mode C requires a '{expectedTableExt}' table file strictly inside the sandbox.");
            }
        }
        else if (!string.Equals(Path.GetExtension(fullExePath), ".exe", StringComparison.OrdinalIgnoreCase))
        {
            return Fail("INVALID_EXECUTABLE_EXTENSION", "Only .exe targets inside the sandbox may be launched.");
        }

        if (HasReparsePointBetween(normalizedSandboxRoot, fullExePath))
        {
            return Fail("SANDBOX_REPARSE_REJECTED", "Target path traverses a reparse point (symlink/junction).");
        }

        if (!File.Exists(fullExePath))
        {
            return Fail(
                isCheatEngineMode ? "TABLE_NOT_FOUND" : "EXECUTABLE_NOT_FOUND",
                $"Target file does not exist inside sandbox: {fullExePath}");
        }

        // Validate WorkingDirectory (defaults to executable parent directory).
        string workingDir = string.IsNullOrWhiteSpace(request.WorkingDirectory)
            ? Path.GetDirectoryName(fullExePath)!
            : request.WorkingDirectory.Trim();

        string normalizedWorkDir;
        try
        {
            normalizedWorkDir = Path.IsPathFullyQualified(workingDir)
                ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(workingDir))
                : Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(normalizedSandboxRoot, workingDir)));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Fail("INVALID_WORKING_DIRECTORY", $"Invalid WorkingDirectory: {ex.Message}");
        }

        bool workDirInside = string.Equals(normalizedWorkDir, normalizedSandboxRoot, StringComparison.OrdinalIgnoreCase)
                             || IsStrictlyInsideRoot(normalizedWorkDir, normalizedSandboxRoot);
        if (!workDirInside)
        {
            return Fail("WORKDIR_OUTSIDE_SANDBOX", "WorkingDirectory must reside inside SandboxRoot.");
        }

        if (!Directory.Exists(normalizedWorkDir) || HasReparsePointBetween(normalizedSandboxRoot, normalizedWorkDir))
        {
            return Fail("INVALID_WORKING_DIRECTORY", "WorkingDirectory does not exist or traverses a reparse point.");
        }

        // Verify pinned SHA-256 hash using constant-time byte comparison.
        string expectedHex = NormalizeSha256Hex(request.Sha256);
        if (expectedHex.Length != 64)
        {
            return Fail("INVALID_SHA256", "Pinned SHA-256 digest must be a valid 64-character hex string.");
        }

        string actualHex;
        try
        {
            actualHex = ComputeFileSha256Hex(fullExePath);
        }
        catch (Exception ex)
        {
            return Fail("SHA256_READ_FAILED", $"Unable to hash target executable: {ex.Message}");
        }

        byte[] expectedBytes = Encoding.ASCII.GetBytes(expectedHex);
        byte[] actualBytes = Encoding.ASCII.GetBytes(actualHex);
        if (!CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes))
        {
            return Fail("SHA256_MISMATCH", $"SHA-256 mismatch: expected {expectedHex}, actual {actualHex}.");
        }

        // In Mode C, independently validate the locally installed official Cheat Engine executable.
        string launchExecutablePath = fullExePath;
        if (isCheatEngineMode)
        {
            ValidatedTrainerLaunchTarget ceValidation = ValidateCheatEngineExecutable(request.CheatEngineExecutablePath);
            if (!ceValidation.Succeeded || string.IsNullOrWhiteSpace(ceValidation.ExecutableFullPath))
            {
                return ceValidation;
            }

            launchExecutablePath = ceValidation.ExecutableFullPath!;
        }

        // Optional PE architecture check (verified against the launched executable: trainer .exe or CE .exe).
        if (!string.IsNullOrWhiteSpace(request.ExpectedArchitecture))
        {
            string? actualArch = TryReadPeMachineLabel(launchExecutablePath);
            if (!ArchitectureMatches(request.ExpectedArchitecture, actualArch))
            {
                return Fail(
                    "ARCHITECTURE_MISMATCH",
                    $"PE architecture mismatch: expected '{request.ExpectedArchitecture}', actual '{actualArch ?? "unknown"}'.");
            }
        }

        return new ValidatedTrainerLaunchTarget(
            Succeeded: true,
            ExecutableFullPath: launchExecutablePath,
            WorkingDirectory: normalizedWorkDir,
            ArtifactKind: request.ArtifactKind,
            PinnedTableFullPath: isCheatEngineMode ? fullExePath : null);
    }

    internal static ValidatedTrainerLaunchTarget ValidateCheatEngineExecutable(string? rawExecutablePath)
    {
        if (string.IsNullOrWhiteSpace(rawExecutablePath))
        {
            return Fail("CHEAT_ENGINE_NOT_CONFIGURED", "Cheat Engine executable path is not configured.");
        }

        string trimmed = rawExecutablePath.Trim();
        if (trimmed.Contains('"', StringComparison.Ordinal))
        {
            return Fail("CHEAT_ENGINE_EXECUTABLE_INVALID", "Cheat Engine executable path must not contain quotes.");
        }

        foreach (char ch in trimmed)
        {
            if (ch == '\0' || ch < 0x20 || ch is '*' or '?' or '<' or '>' or '|')
            {
                return Fail("CHEAT_ENGINE_EXECUTABLE_INVALID", "Cheat Engine executable path contains invalid characters.");
            }
        }

        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return Fail("CHEAT_ENGINE_EXECUTABLE_INVALID", "UNC or device paths are rejected for Cheat Engine executable.");
        }

        if (!Path.IsPathFullyQualified(trimmed)
            || trimmed.Length < 4
            || !char.IsAsciiLetter(trimmed[0])
            || trimmed[1] != ':'
            || (trimmed[2] != '\\' && trimmed[2] != '/'))
        {
            return Fail("CHEAT_ENGINE_EXECUTABLE_INVALID", "Cheat Engine executable must be a local drive-rooted path.");
        }

        string[] rawSegments = trimmed.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (rawSegments.Any(static s => s is "." or ".."))
        {
            return Fail("CHEAT_ENGINE_EXECUTABLE_INVALID", "Relative traversal segments are rejected in Cheat Engine path.");
        }

        string fullCePath;
        try
        {
            fullCePath = Path.GetFullPath(trimmed);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Fail("CHEAT_ENGINE_EXECUTABLE_INVALID", $"Malformed Cheat Engine path: {ex.Message}");
        }

        if (!string.Equals(Path.GetExtension(fullCePath), ".exe", StringComparison.OrdinalIgnoreCase))
        {
            return Fail("CHEAT_ENGINE_EXECUTABLE_INVALID", "Cheat Engine executable must have a .exe extension.");
        }

        if (!File.Exists(fullCePath))
        {
            return Fail("CHEAT_ENGINE_EXECUTABLE_INVALID", $"Cheat Engine executable does not exist: {fullCePath}");
        }

        try
        {
            FileAttributes attrs = File.GetAttributes(fullCePath);
            if ((attrs & FileAttributes.Directory) != 0)
            {
                return Fail("CHEAT_ENGINE_EXECUTABLE_INVALID", "Cheat Engine path points to a directory.");
            }

            if (HasReparsePointToDriveRoot(fullCePath))
            {
                return Fail("CHEAT_ENGINE_REPARSE_REJECTED", "Cheat Engine executable or an ancestor directory cannot be a symlink or reparse point.");
            }
        }
        catch (Exception ex)
        {
            return Fail("CHEAT_ENGINE_EXECUTABLE_INVALID", $"Unable to inspect Cheat Engine file attributes: {ex.Message}");
        }

        if (!IsValidNonDllPeExecutable(fullCePath))
        {
            return Fail("CHEAT_ENGINE_NOT_PE", "Configured Cheat Engine file is not a valid Windows PE executable (.exe).");
        }

        return new ValidatedTrainerLaunchTarget(
            Succeeded: true,
            ExecutableFullPath: fullCePath);
    }

    /// <summary>
    /// Closes the TOCTOU window between SHA-256 verification and <c>CreateProcessW</c>: opens the validated image with
    /// <c>FileShare.Read</c> (denying write/delete/rename to every other opener), re-hashes through that same handle and
    /// returns it to be held until the process has been created. Returns <see langword="null"/> when the file cannot be
    /// locked or no longer matches <paramref name="expectedSha256"/>.
    /// </summary>
    public static FileStream? OpenVerifiedImageLock(string executableFullPath, string? expectedSha256)
    {
        string expectedHex = NormalizeSha256Hex(expectedSha256);
        if (expectedHex.Length != 64)
        {
            return null;
        }

        FileStream? stream = null;
        try
        {
            stream = new FileStream(executableFullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            byte[] actual = Encoding.ASCII.GetBytes(Convert.ToHexStringLower(SHA256.HashData(stream)));
            if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expectedHex), actual))
            {
                return stream;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Treated as verification failure below.
        }

        stream?.Dispose();
        return null;
    }

    /// <summary>
    /// Closes the TOCTOU window on the external official Cheat Engine executable between validation and
    /// <c>CreateProcessW</c>: opens the file with <c>FileShare.Read</c> (blocking writes/renames) and verifies
    /// it is a valid non-DLL PE executable through that same handle.
    /// </summary>
    public static FileStream? OpenVerifiedCheatEnginePeLock(string ceExecutableFullPath)
    {
        if (string.IsNullOrWhiteSpace(ceExecutableFullPath))
        {
            return null;
        }

        FileStream? stream = null;
        try
        {
            if (HasReparsePointToDriveRoot(ceExecutableFullPath))
            {
                return null;
            }

            stream = new FileStream(ceExecutableFullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length < 64)
            {
                stream.Dispose();
                return null;
            }

            using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
            if (pe.PEHeaders.PEHeader is not null
                && (pe.PEHeaders.CoffHeader.Characteristics & Characteristics.Dll) == 0)
            {
                return stream;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            // Treated as verification failure below.
        }

        stream?.Dispose();
        return null;
    }

    public static string ComputeFileSha256Hex(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        byte[] hash = SHA256.HashData(fs);
        return Convert.ToHexStringLower(hash);
    }

    private static bool IsStrictlyInsideRoot(string fullCandidate, string normalizedRoot)
    {
        string prefix = normalizedRoot + Path.DirectorySeparatorChar;
        return fullCandidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasReparsePointBetween(string normalizedRoot, string fullTargetPath)
    {
        string? current = fullTargetPath;
        while (!string.IsNullOrWhiteSpace(current))
        {
            if (IsReparsePoint(current))
            {
                return true;
            }

            if (string.Equals(Path.TrimEndingDirectorySeparator(current), normalizedRoot, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            current = Path.GetDirectoryName(current);
        }

        return false;
    }

    private static bool HasReparsePointToDriveRoot(string fullTargetPath)
    {
        string normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullTargetPath));
        string? rootAnchor = Path.GetPathRoot(normalized);
        string? trimmedRoot = string.IsNullOrWhiteSpace(rootAnchor)
            ? null
            : Path.TrimEndingDirectorySeparator(rootAnchor);

        string? current = normalized;
        while (!string.IsNullOrWhiteSpace(current))
        {
            if (trimmedRoot is not null && string.Equals(current, trimmedRoot, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            if (IsReparsePoint(current))
            {
                return true;
            }

            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrWhiteSpace(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            current = Path.TrimEndingDirectorySeparator(parent);
        }

        return false;
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            FileAttributes attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return false;
        }
    }

    private static string NormalizeSha256Hex(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        string trimmed = raw.Trim().ToLowerInvariant();
        if (trimmed.Length != 64)
        {
            return string.Empty;
        }

        foreach (char c in trimmed)
        {
            bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
            if (!isHex)
            {
                return string.Empty;
            }
        }

        return trimmed;
    }

    private static bool IsValidNonDllPeExecutable(string filePath)
    {
        try
        {
            var fi = new FileInfo(filePath);
            if (fi.Length < 64)
            {
                return false;
            }

            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var pe = new PEReader(fs);
            if (pe.PEHeaders.PEHeader is null)
            {
                return false;
            }

            return (pe.PEHeaders.CoffHeader.Characteristics & Characteristics.Dll) == 0;
        }
        catch
        {
            return false;
        }
    }

    private static string? TryReadPeMachineLabel(string filePath)
    {
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var pe = new PEReader(fs);
            return pe.PEHeaders.CoffHeader.Machine switch
            {
                Machine.I386 => "I386",
                Machine.Amd64 => "AMD64",
                Machine.Arm64 => "ARM64",
                var other => other.ToString(),
            };
        }
        catch
        {
            return null;
        }
    }

    private static bool ArchitectureMatches(string expected, string? actual)
    {
        if (string.IsNullOrWhiteSpace(actual))
        {
            return false;
        }

        string normExpected = NormalizeArch(expected);
        string normActual = NormalizeArch(actual);
        return string.Equals(normExpected, normActual, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeArch(string value) =>
        value.Trim().ToUpperInvariant() switch
        {
            "X86" or "I386" or "WIN32" => "I386",
            "X64" or "AMD64" or "X86_64" => "AMD64",
            "ARM64" => "ARM64",
            var other => other,
        };

    private static ValidatedTrainerLaunchTarget Fail(string code, string message) =>
        new(Succeeded: false, ErrorCode: code, ErrorMessage: message);
}
