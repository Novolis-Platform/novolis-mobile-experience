using System.Security.Cryptography;
using System.Text.Json;
using Novolis.IO.Mobile.Android;

namespace Novolis.MobileExperience.Provisioning;

/// <summary>
/// Applies an already reviewed cleanup plan.
/// </summary>
public static class AndroidCleanupExecutor
{
    /// <summary>
    /// Backs up each candidate APK, then applies the planned operation.
    /// User-installed packages require a local APK backup. System-image
    /// packages may use recovery metadata when the ADB shell cannot read the
    /// immutable image path.
    /// </summary>
    public static async Task<AndroidCleanupExecution> ExecuteAsync(
        AndroidDebugBridge adb,
        AndroidCleanupPlan plan,
        string outputDirectory,
        string? serial,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(adb);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);

        var backupDirectory = Path.Combine(Path.GetFullPath(outputDirectory), "apk-backup");
        Directory.CreateDirectory(backupDirectory);
        var state = new CleanupExecutionState();
        var backupFailure = await BackupRemovalsAsync(
            adb,
            plan,
            backupDirectory,
            serial,
            state,
            cancellationToken).ConfigureAwait(false);
        if (backupFailure is not null)
            return backupFailure;

        var adminFailure = await RemoveDeviceAdminsAsync(adb, plan, serial, state, cancellationToken)
            .ConfigureAwait(false);
        if (adminFailure is not null)
            return adminFailure;

        var removalFailure = await ApplyPackageRemovalsAsync(adb, plan, serial, state, cancellationToken)
            .ConfigureAwait(false);
        if (removalFailure is not null)
            return removalFailure;

        return state.ToSuccessResult();
    }

    private sealed class CleanupExecutionState
    {
        public List<string> Backups { get; } = [];
        public List<AndroidSystemImageEvidence> SystemImageEvidence { get; } = [];
        public List<string> RemovedDeviceAdminComponents { get; } = [];
        public List<string> RemovedPackages { get; } = [];

        public AndroidCleanupExecution ToSuccessResult() =>
            new()
            {
                Ok = true,
                Backups = Backups,
                SystemImageEvidence = SystemImageEvidence,
                RemovedDeviceAdminComponents = RemovedDeviceAdminComponents,
                RemovedPackages = RemovedPackages,
            };

        public AndroidCleanupExecution ToFailure(string failure) =>
            new()
            {
                Backups = Backups,
                SystemImageEvidence = SystemImageEvidence,
                RemovedDeviceAdminComponents = RemovedDeviceAdminComponents,
                RemovedPackages = RemovedPackages,
                Failure = failure,
            };
    }

    private static async Task<AndroidCleanupExecution?> BackupRemovalsAsync(
        AndroidDebugBridge adb,
        AndroidCleanupPlan plan,
        string backupDirectory,
        string? serial,
        CleanupExecutionState state,
        CancellationToken cancellationToken)
    {
        foreach (var decision in plan.Removals)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var failure = await BackupRemovalAsync(adb, decision, backupDirectory, serial, state, cancellationToken)
                .ConfigureAwait(false);
            if (failure is not null)
                return state.ToFailure(failure);
        }

        return null;
    }

    private static async Task<string?> BackupRemovalAsync(
        AndroidDebugBridge adb,
        AndroidCleanupDecision decision,
        string backupDirectory,
        string? serial,
        CleanupExecutionState state,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(decision.Package.ApkPath))
            return await RecordMissingApkPathAsync(backupDirectory, decision, state, cancellationToken)
                .ConfigureAwait(false);

        var backupPath = Path.Combine(backupDirectory, $"{decision.Package.PackageName}.apk");
        var backup = await adb.PullAsync(decision.Package.ApkPath, backupPath, serial, cancellationToken)
            .ConfigureAwait(false);
        if (!backup.Ok || !File.Exists(backupPath))
            return await RecordBackupFailureAsync(backupDirectory, decision, state, backup.Message, cancellationToken)
                .ConfigureAwait(false);
        if (new FileInfo(backupPath).Length == 0)
            return await RecordBackupFailureAsync(backupDirectory, decision, state, "APK backup was empty.", cancellationToken)
                .ConfigureAwait(false);

        await WriteHashAsync(backupPath, cancellationToken).ConfigureAwait(false);
        state.Backups.Add(backupPath);
        return null;
    }

    private static async Task<string?> RecordMissingApkPathAsync(
        string backupDirectory,
        AndroidCleanupDecision decision,
        CleanupExecutionState state,
        CancellationToken cancellationToken)
    {
        if (CanUseSystemImageRecovery(decision))
        {
            state.SystemImageEvidence.Add(
                await WriteSystemImageEvidenceAsync(
                        backupDirectory,
                        decision,
                        "PackageManager did not report an APK path.",
                        cancellationToken)
                    .ConfigureAwait(false));
            return null;
        }

        return $"Cannot safely remove {decision.Package.PackageName}: PackageManager did not report an APK path.";
    }

    private static async Task<string?> RecordBackupFailureAsync(
        string backupDirectory,
        AndroidCleanupDecision decision,
        CleanupExecutionState state,
        string message,
        CancellationToken cancellationToken)
    {
        if (CanUseSystemImageRecovery(decision))
        {
            state.SystemImageEvidence.Add(
                await WriteSystemImageEvidenceAsync(backupDirectory, decision, message, cancellationToken)
                    .ConfigureAwait(false));
            return null;
        }

        return $"Cannot safely remove {decision.Package.PackageName}: APK backup failed ({message}).";
    }

    private static async Task<AndroidCleanupExecution?> RemoveDeviceAdminsAsync(
        AndroidDebugBridge adb,
        AndroidCleanupPlan plan,
        string? serial,
        CleanupExecutionState state,
        CancellationToken cancellationToken)
    {
        foreach (var component in plan.Profile.ActiveDeviceAdminComponentsToRemove)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var deviceAdminRemoval = await RemoveActiveDeviceAdminAsync(adb, component, serial, cancellationToken)
                .ConfigureAwait(false);
            if (!deviceAdminRemoval.Ok)
                return state.ToFailure(deviceAdminRemoval.Message);
            if (deviceAdminRemoval.Message.StartsWith("Removed ", StringComparison.Ordinal))
                state.RemovedDeviceAdminComponents.Add(component);
        }

        return null;
    }

    private static async Task<AndroidCleanupExecution?> ApplyPackageRemovalsAsync(
        AndroidDebugBridge adb,
        AndroidCleanupPlan plan,
        string? serial,
        CleanupExecutionState state,
        CancellationToken cancellationToken)
    {
        foreach (var decision in plan.Removals)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var removal = await ExecuteRemovalOperationAsync(adb, decision, serial, cancellationToken)
                .ConfigureAwait(false);
            if (!removal.Ok)
            {
                return state.ToFailure(
                    $"Package removal failed for {decision.Package.PackageName}: {removal.Message}");
            }

            state.RemovedPackages.Add(decision.Package.PackageName);
        }

        return null;
    }

    private static Task<AdbOperationResult> ExecuteRemovalOperationAsync(
        AndroidDebugBridge adb,
        AndroidCleanupDecision decision,
        string? serial,
        CancellationToken cancellationToken) =>
        decision.Operation switch
        {
            "uninstall" => adb.UninstallAsync(decision.Package.PackageName, serial, cancellationToken),
            "remove-for-user" => RemoveForUserAsync(adb, decision.Package.PackageName, serial, cancellationToken),
            _ => Task.FromResult(AdbOperationResult.Fail(
                "package-removal",
                $"Unsupported cleanup operation '{decision.Operation}'.")),
        };

    private static bool CanUseSystemImageRecovery(AndroidCleanupDecision decision) =>
        decision.Package.IsSystem
        && string.Equals(
            decision.Operation,
            "remove-for-user",
            StringComparison.Ordinal);

    private static async Task<AndroidSystemImageEvidence> WriteSystemImageEvidenceAsync(
        string backupDirectory,
        AndroidCleanupDecision decision,
        string failure,
        CancellationToken cancellationToken)
    {
        var evidence = new AndroidSystemImageEvidence
        {
            PackageName = decision.Package.PackageName,
            ApkPath = decision.Package.ApkPath,
            VersionCode = decision.Package.VersionCode,
            BackupFailure = failure,
        };
        var evidencePath = Path.Combine(
            backupDirectory,
            $"{decision.Package.PackageName}.system-image.json");
        await File.WriteAllTextAsync(
                evidencePath,
                JsonSerializer.Serialize(
                    evidence,
                    new JsonSerializerOptions { WriteIndented = true }),
                cancellationToken)
            .ConfigureAwait(false);
        await WriteHashAsync(evidencePath, cancellationToken).ConfigureAwait(false);
        return evidence;
    }

    private static async Task<AdbOperationResult> RemoveForUserAsync(
        AndroidDebugBridge adb,
        string packageName,
        string? serial,
        CancellationToken cancellationToken)
    {
        var result = await adb.ShellAsync(
                $"pm uninstall --user 0 {packageName}",
                serial,
                cancellationToken)
            .ConfigureAwait(false);
        if (!result.Ok && ContainsDevicePolicyRemovalError(result))
        {
            var disable = await adb.ShellAsync(
                    $"pm disable-user --user 0 {packageName}",
                    serial,
                    cancellationToken)
                .ConfigureAwait(false);
            if (!disable.Ok
                || !disable.StdOut.Contains("disabled-user", StringComparison.OrdinalIgnoreCase))
            {
                return AdbOperationResult.Fail(
                    "remove-for-user",
                    $"Android policy blocked removal of {packageName}, and " +
                    $"disabling it failed: {disable.Diagnostic}",
                    disable);
            }

            result = await adb.ShellAsync(
                    $"pm uninstall --user 0 {packageName}",
                    serial,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        var succeeded = result.Ok
            && string.Equals(result.StdOut.Trim(), "Success", StringComparison.OrdinalIgnoreCase);
        return succeeded
            ? AdbOperationResult.Success(
                "remove-for-user",
                $"Removed {packageName} for Android user 0.",
                result)
            : AdbOperationResult.Fail(
                "remove-for-user",
                $"pm uninstall --user 0 did not return Success for {packageName}: " +
                (result.Diagnostic.Length == 0 ? "no diagnostic output" : result.Diagnostic),
                result);
    }

    private static bool ContainsDevicePolicyRemovalError(AdbProcessResult result) =>
        result.StdOut.Contains(
            "DELETE_FAILED_DEVICE_POLICY_MANAGER",
            StringComparison.OrdinalIgnoreCase)
        || result.StdErr.Contains(
            "DELETE_FAILED_DEVICE_POLICY_MANAGER",
            StringComparison.OrdinalIgnoreCase);

    private static bool ContainsDevicePolicyNonTestAdminError(AdbProcessResult result) =>
        result.StdOut.Contains("non-test admin", StringComparison.OrdinalIgnoreCase)
        || result.StdErr.Contains("non-test admin", StringComparison.OrdinalIgnoreCase);

    private static async Task<AdbOperationResult> RemoveActiveDeviceAdminAsync(
        AndroidDebugBridge adb,
        string component,
        string? serial,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(component)
            || component.Any(char.IsWhiteSpace)
            || component.Count(character => character == '/') != 1)
        {
            return AdbOperationResult.Fail(
                "remove-active-admin",
                $"Invalid device-admin component in cleanup profile: {component}");
        }

        var before = await adb.ShellAsync(
                "dumpsys device_policy",
                serial,
                cancellationToken)
            .ConfigureAwait(false);
        if (!before.Ok)
        {
            return AdbOperationResult.Fail(
                "remove-active-admin",
                $"Could not inspect device-admin state before removing {component}: " +
                before.Diagnostic,
                before);
        }

        if (!before.StdOut.Contains(component, StringComparison.Ordinal))
        {
            return AdbOperationResult.Success(
                "remove-active-admin",
                $"No active device admin found for {component}.",
                before);
        }

        var removal = await adb.ShellAsync(
                $"dpm remove-active-admin --user 0 {component}",
                serial,
                cancellationToken)
            .ConfigureAwait(false);
        if (!removal.Ok)
        {
            if (ContainsDevicePolicyNonTestAdminError(removal))
            {
                return AdbOperationResult.Success(
                    "remove-active-admin",
                    $"Active device admin {component} is non-test; " +
                    "package removal will disable it before retrying.",
                    removal);
            }

            return AdbOperationResult.Fail(
                "remove-active-admin",
                $"Could not remove active device admin {component}: " +
                removal.Diagnostic,
                removal);
        }

        var after = await adb.ShellAsync(
                "dumpsys device_policy",
                serial,
                cancellationToken)
            .ConfigureAwait(false);
        if (!after.Ok || after.StdOut.Contains(component, StringComparison.Ordinal))
        {
            return AdbOperationResult.Fail(
                "remove-active-admin",
                $"Device admin {component} remained active after removal.",
                after);
        }

        return AdbOperationResult.Success(
            "remove-active-admin",
            $"Removed {component}.",
            removal);
    }

    private static async Task WriteHashAsync(
        string path,
        CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken)
            .ConfigureAwait(false);
        await File.WriteAllTextAsync(
                path + ".sha256",
                Convert.ToHexString(hash),
                cancellationToken)
            .ConfigureAwait(false);
    }
}
