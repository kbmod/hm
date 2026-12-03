using System.Globalization;
using System.Text;
using DpcTweaker.Core.Detection;
using DpcTweaker.Core.Native;
using DpcTweaker.Core.Tweaks;
using Microsoft.Win32;

namespace DpcTweaker.Core.Infra;

/// <summary>Puts recorded before-states back, per tweak or all at once.</summary>
public static class JournalRestorer
{
    public static void RestoreTweak(Journal journal, string tweakId)
    {
        var entries = journal.OriginalsFor(tweakId).Reverse().ToList();
        var errors = new List<string>();
        foreach (var e in entries)
        {
            try { Restore(e); }
            catch (Exception ex) { errors.Add(ex.Message); Log.Error($"Revert {tweakId} {e.Kind} {e.Target}: {ex.Message}"); }
        }
        if (errors.Count > 0) throw new InvalidOperationException(string.Join(" ", errors));
        journal.ClearTweak(tweakId);
        journal.Flush();
        Log.Info("Reverted " + tweakId);
    }

    /// <summary>Restores the oldest recorded state of every target, newest change first.</summary>
    public static (int Restored, List<string> Errors) RestoreAll(Journal journal)
    {
        var errors = new List<string>();
        int ok = 0;
        foreach (var e in journal.OldestPerTarget())
        {
            try { Restore(e); ok++; }
            catch (Exception ex) { errors.Add($"{e.Kind} {e.Target}: {ex.Message}"); }
        }
        if (errors.Count == 0)
        {
            // A journal that failed to load has no idea what is still changed. Clearing it
            // (and the undo script built from it) would destroy the only record that is left.
            if (journal.ClearAll())
            {
                journal.Flush();
            }
            else
            {
                errors.Add("The journal couldn't be read when the app started, so nothing was cleared and undo-all.ps1 was left as it was. Restore from a backup set (Backups\\), then use Recover or delete journal.json by hand.");
            }
        }
        Log.Info($"Revert all: {ok} restored, {errors.Count} failed");
        return (ok, errors);
    }

    public static void Restore(JournalEntry e)
    {
        switch (e.Kind)
        {
            case "reg":
                RestoreReg(e);
                break;
            case "power":
                RestorePower(e);
                break;
            case "power-active":
                if (Guid.TryParse(e.Data, out var active) && PowerApi.Exists(active)) PowerApi.SetActive(active);
                break;
            case "plan-created":
                if (Guid.TryParse(e.Target, out var plan) && PowerApi.Exists(plan))
                {
                    if (PowerApi.GetActive() == plan) PowerApi.SetActive(PowerApi.Balanced);
                    PowerApi.Delete(plan);
                }
                break;
            case "task":
                if (TaskSched.Query(e.Target).Exists) TaskSched.Delete(e.Target);
                break;
            case "file":
                if (!e.Existed && File.Exists(e.Target)) File.Delete(e.Target);
                break;
            case "devicepower":
                DevicePower.RestoreFromBackup();
                break;
            case "svc":
            {
                var (start, delayed) = ServiceControl.SplitJournal(e.Data);
                var t = StartTypes.FromRegistry(start, delayed);
                if (t is StartType.Auto or StartType.AutoDelayed
                    or StartType.Manual or StartType.Disabled
                    && RegistryOps.KeyExists(@"HKLM\SYSTEM\CurrentControlSet\Services\" + e.Target))
                {
                    ServiceControl.SetStart(e.Target, t);
                    // sc.exe writes Start only: put the second half of the pair back as well.
                    ServiceControl.RestoreDelayedAutostart(e.Target, delayed);
                }
                break;
            }
            case "task-enabled":
                if (e.Data == "1" && TaskSched.Query(e.Target).Exists) TaskSched.SetEnabled(e.Target, true);
                break;
            case "restorepoint":
                // Target = drive, Data = "1" when the app turned System Protection on for it.
                if (e.Data == "1") RestorePoint.DisableProtection(e.Target);
                break;
            default:
                Log.Warn("Unknown journal entry kind: " + e.Kind);
                break;
        }
    }

    private static (string Key, string Name) SplitRegTarget(string target)
    {
        int bar = target.LastIndexOf('|');
        if (bar <= 0) throw new InvalidDataException($"Invalid registry journal target: {target}.");
        return (target[..bar], target[(bar + 1)..]);
    }

    private static void RestoreReg(JournalEntry e)
    {
        var (key, name) = SplitRegTarget(e.Target);
        if (!e.Existed)
        {
            RegistryOps.DeleteValue(key, name);
            return;
        }

        var (kind, data) = RequireRegistryBeforeState(e);
        var valueKind = Enum.Parse<RegistryValueKind>(kind);
        RegistryOps.Write(key, name, valueKind, RegValue.Deserialize(valueKind, data));
    }

    private static (string Kind, string Data) RequireRegistryBeforeState(JournalEntry e)
    {
        if (e.ValueKind is null || e.Data is null
            || !Enum.TryParse<RegistryValueKind>(e.ValueKind, out var kind)
            || kind == RegistryValueKind.Unknown || !Enum.IsDefined(kind))
            throw new InvalidDataException($"Missing or unsupported original registry data for {e.Target}.");
        return (kind.ToString(), e.Data);
    }

    public static string PowerTarget(Guid scheme, Guid sub, Guid setting, bool dc) =>
        $"{scheme}|{sub}|{setting}|{(dc ? "DC" : "AC")}";

    private static void RestorePower(JournalEntry e)
    {
        var parts = e.Target.Split('|');
        var scheme = Guid.Parse(parts[0]);
        var sub = Guid.Parse(parts[1]);
        var setting = Guid.Parse(parts[2]);
        bool dc = parts[3] == "DC";
        if (!PowerApi.Exists(scheme) || e.Data is null) return;
        uint value = uint.Parse(e.Data, CultureInfo.InvariantCulture);
        if (dc) PowerApi.WriteDc(scheme, sub, setting, value);
        else PowerApi.WriteAc(scheme, sub, setting, value);
        if (PowerApi.GetActive() == scheme) PowerApi.SetActive(scheme);
    }

    // ------------------------------------------------------------------ undo-all.ps1

    /// <summary>A PowerShell script that undoes everything in the journal, without the app.</summary>
    public static string BuildUndoScript(Journal journal)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Stutter Guard - undo script, generated " + DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
        sb.AppendLine("# Undoes every change the app recorded. Run as administrator (also works in Safe Mode), then restart.");
        sb.AppendLine("$ErrorActionPreference = 'Continue'");
        sb.AppendLine("$p = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())");
        sb.AppendLine("if (-not $p.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { $child = Start-Process powershell.exe -Verb RunAs -Wait -PassThru -ErrorAction Stop -ArgumentList \"-NoProfile -ExecutionPolicy Bypass -File `\"$PSCommandPath`\"\"; exit $child.ExitCode }");
        sb.AppendLine("""
$script:registryErrors = [System.Collections.Generic.List[string]]::new()

function Open-UndoRegistryKey($path, [bool]$create) {
    if ($path -notmatch '^Registry::(HKEY_LOCAL_MACHINE|HKEY_CURRENT_USER|HKEY_CLASSES_ROOT|HKEY_USERS)\\(.+)$') {
        throw "Unsupported registry path: $path"
    }
    $subKey = $Matches[2]
    $hive = switch ($Matches[1]) {
        'HKEY_LOCAL_MACHINE' { [Microsoft.Win32.RegistryHive]::LocalMachine }
        'HKEY_CURRENT_USER'  { [Microsoft.Win32.RegistryHive]::CurrentUser }
        'HKEY_CLASSES_ROOT'  { [Microsoft.Win32.RegistryHive]::ClassesRoot }
        'HKEY_USERS'         { [Microsoft.Win32.RegistryHive]::Users }
    }
    # Match the app's 64-bit view and treat the registry path literally.
    $base = [Microsoft.Win32.RegistryKey]::OpenBaseKey($hive, [Microsoft.Win32.RegistryView]::Registry64)
    try {
        if ($create) { return $base.CreateSubKey($subKey, $true) }
        return $base.OpenSubKey($subKey, $true)
    } finally { $base.Dispose() }
}

function RegSet($path, $name, [Microsoft.Win32.RegistryValueKind]$type, $value) {
    $key = $null
    try {
        $key = Open-UndoRegistryKey $path $true
        if ($null -eq $key) { throw 'Could not open the key for writing.' }
        switch ($type) {
            'DWord'       { $value = [int]$value }
            'QWord'       { $value = [long]$value }
            'Binary'      { $value = [byte[]]$value }
            'None'        { $value = [byte[]]$value }
            'MultiString' { $value = [string[]]$value }
            default      { $value = [string]$value }
        }
        $key.SetValue($name, $value, $type)
        if ($key.GetValueKind($name) -ne $type) { throw 'Registry type did not match after the write.' }
        # .NET reports REG_NONE's kind but does not reliably return its raw bytes.
        if ($type -ne [Microsoft.Win32.RegistryValueKind]::None) {
            $actual = $key.GetValue($name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
            if (-not [System.Collections.StructuralComparisons]::StructuralEqualityComparer.Equals($value, $actual)) {
                throw 'Registry value did not match after the write.'
            }
        }
        Write-Host "Restored $path | $name"
    } catch {
        $script:registryErrors.Add("${path} | ${name}: $($_.Exception.Message)")
    } finally {
        if ($null -ne $key) { $key.Dispose() }
    }
}

function RegDel($path, $name) {
    $key = $null
    try {
        $key = Open-UndoRegistryKey $path $false
        if ($null -ne $key -and $key.GetValueNames() -contains $name) {
            $key.DeleteValue($name, $true)
            if ($key.GetValueNames() -contains $name) { throw 'Registry value still present after deletion.' }
        }
        Write-Host "Absent $path | $name"
    } catch {
        $script:registryErrors.Add("${path} | ${name}: $($_.Exception.Message)")
    } finally {
        if ($null -ne $key) { $key.Dispose() }
    }
}
""");
        sb.AppendLine();

        foreach (var e in journal.OldestPerTarget())
        {
            sb.AppendLine("# " + e.TweakId);
            switch (e.Kind)
            {
                case "reg":
                {
                    var (key, name) = SplitRegTarget(e.Target);
                    string path = PowerShellBridge.Quote("Registry::" + RegistryOps.LongForm(key));
                    if (e.Existed)
                    {
                        try
                        {
                            var (kind, data) = RequireRegistryBeforeState(e);
                            sb.AppendLine($"RegSet {path} {PowerShellBridge.Quote(name)} '{kind}' {PsValue(kind, data)}");
                        }
                        catch (Exception ex) when (ex is InvalidDataException or FormatException or OverflowException or InvalidCastException)
                        {
                            sb.AppendLine($"$script:registryErrors.Add({PowerShellBridge.Quote($"Cannot restore {e.Target}: {ex.Message}")})");
                        }
                    }
                    else
                        sb.AppendLine($"RegDel {path} {PowerShellBridge.Quote(name)}");
                    break;
                }
                case "power":
                {
                    var parts = e.Target.Split('|');
                    string verb = parts[3] == "DC" ? "/setdcvalueindex" : "/setacvalueindex";
                    sb.AppendLine($"powercfg {verb} {parts[0]} {parts[1]} {parts[2]} {e.Data}");
                    sb.AppendLine($"if ((powercfg /getactivescheme) -match '{parts[0]}') {{ powercfg /setactive {parts[0]} }}");
                    break;
                }
                case "power-active":
                    sb.AppendLine($"powercfg /setactive {e.Data}");
                    break;
                case "plan-created":
                    sb.AppendLine($"if ((powercfg /getactivescheme) -match '{e.Target}') {{ powercfg /setactive {PowerApi.Balanced} }}");
                    sb.AppendLine($"powercfg /delete {e.Target}");
                    break;
                case "task":
                    sb.AppendLine($"schtasks /Delete /TN {PowerShellBridge.Quote(e.Target)} /F");
                    break;
                case "file":
                    if (!e.Existed) sb.AppendLine($"Remove-Item -LiteralPath {PowerShellBridge.Quote(e.Target)} -Force -ErrorAction SilentlyContinue");
                    break;
                case "devicepower":
                    sb.AppendLine(DevicePower.RestoreScript);
                    break;
                case "svc":
                {
                    var (start, delayed) = ServiceControl.SplitJournal(e.Data);
                    var t = StartTypes.FromRegistry(start, delayed);
                    if (t is StartType.Auto or StartType.AutoDelayed
                        or StartType.Manual or StartType.Disabled)
                    {
                        sb.AppendLine($"sc.exe config {PowerShellBridge.Quote(e.Target)} start= {StartTypes.ScWord(t)}");
                        // sc.exe doesn't touch DelayedAutostart, so restore that value separately:
                        // a service that was "auto, delayed" would otherwise come back plain auto.
                        string svcKey = PowerShellBridge.Quote("Registry::" +
                            RegistryOps.LongForm(@"HKLM\SYSTEM\CurrentControlSet\Services\" + e.Target));
                        if (delayed is null) sb.AppendLine($"RegDel {svcKey} 'DelayedAutostart'");
                        else sb.AppendLine($"RegSet {svcKey} 'DelayedAutostart' 'DWord' {unchecked((int)delayed.Value)}");
                    }
                    break;
                }
                case "task-enabled":
                    if (e.Data == "1") sb.AppendLine($"schtasks /Change /TN {PowerShellBridge.Quote(e.Target)} /ENABLE");
                    break;
                case "restorepoint":
                    if (e.Data == "1")
                    {
                        sb.AppendLine($"# System Protection was off on {e.Target} before the app turned it on.");
                        sb.AppendLine($"Disable-ComputerRestore -Drive {PowerShellBridge.Quote(e.Target + "\\")} -ErrorAction SilentlyContinue");
                    }
                    break;
            }
        }
        sb.AppendLine();
        sb.AppendLine("""
$exitCode = 0
if ($script:registryErrors.Count -gt 0) {
    $script:registryErrors | ForEach-Object { Write-Error -Message $_ -ErrorAction Continue }
    Write-Host 'Registry rollback incomplete. Keep the journal and undo script for recovery.'
    $exitCode = 1
} else {
    Write-Host 'Registry rollback finished. Review any other errors above before restarting Windows.'
}
if ([Environment]::UserInteractive) { Read-Host 'Press Enter to close' }
exit $exitCode
""");
        return sb.ToString();
    }

    public static void WriteUndoScripts(Journal journal, BackupSet? backup)
    {
        try
        {
            // The undo script is the only way back when the app can't run. If the journal
            // failed to load, what we have in memory is empty, and rewriting the script
            // from it would replace a good restore path with a no-op.
            if (journal.IsDegraded && journal.EntryCount == 0 && IsNonEmptyFile(Paths.UndoAllScript))
            {
                Log.Warn("undo-all.ps1 left untouched: the journal couldn't be read at startup, so regenerating it would lose the restore script.");
                return;
            }

            string script = BuildUndoScript(journal);
            WriteAtomic(Paths.UndoAllScript, script);
            if (backup is not null)
                WriteAtomic(Path.Combine(backup.Folder, "undo.ps1"), script);
        }
        catch (Exception ex)
        {
            Log.Warn("Couldn't write undo.ps1: " + ex.Message);
        }
    }

    private static bool IsNonEmptyFile(string path)
    {
        try { return File.Exists(path) && new FileInfo(path).Length > 0; }
        catch { return false; }
    }

    /// <summary>Temp file, then swap: a crash mid-write leaves the previous script in place.</summary>
    private static void WriteAtomic(string path, string text)
    {
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        File.Move(tmp, path, overwrite: true);
    }

    private static string PsValue(string valueKind, string data) => valueKind switch
    {
        nameof(RegistryValueKind.DWord) => unchecked((int)uint.Parse(data, CultureInfo.InvariantCulture)).ToString(CultureInfo.InvariantCulture),
        nameof(RegistryValueKind.QWord) => unchecked((long)ulong.Parse(data, CultureInfo.InvariantCulture)).ToString(CultureInfo.InvariantCulture),
        nameof(RegistryValueKind.Binary) => BinaryLiteral(data),
        nameof(RegistryValueKind.None) => BinaryLiteral(data),
        nameof(RegistryValueKind.MultiString) => "@(" + string.Join(",", ((string[])RegValue.Deserialize(RegistryValueKind.MultiString, data)).Select(PowerShellBridge.Quote)) + ")",
        _ => PowerShellBridge.Quote(data),
    };

    private static string BinaryLiteral(string data) => data.Length == 0
        ? "([byte[]]@())"
        : "([byte[]](" + string.Join(",", Convert.FromHexString(data).Select(b => "0x" + b.ToString("X2"))) + "))";
}