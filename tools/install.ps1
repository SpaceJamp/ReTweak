<#
.SYNOPSIS
  Builds ReTweak and installs it to C:\Program Files\ReTweak, where only administrators can change it.

.DESCRIPTION
  ReTweak runs as administrator (PawnIO hotspot, fan control) and can start with Windows at highest
  privileges. Run from the build folder, anything running as you could replace its files and get
  administrator rights at your next logon. Installed here, it can't.

  1. Publishes a self-contained Release build of the app and the CLI as you (no admin needed), into artifacts\publish. Self-contained
     means ReTweak carries its own .NET runtime, so the DOTNET_ROOT environment variable can't redirect it.
  2. Records a SHA-256 of every file it built in a manifest.
  3. Asks for administrator rights once (UAC), closes a running ReTweak, copies the build to an admin-only staging
     folder (Program Files\ReTweak.install), checks every file against the manifest, then copies it to
     C:\Program Files\ReTweak, adds it to the Start menu and starts it. If Start with Windows is on, the installed
     copy moves the logon task to itself.

  The elevated half runs from this script as it was read when you started it (an encoded command), not from the file:
  the script and the build sit in your folder, where anything running as you could swap them while the UAC prompt is
  up. The manifest's own hash travels inside that command, so a swapped build is refused.

  Run it again to update. Settings and learned data stay in %LocalAppData%\ReTweak.

  -Uninstall closes ReTweak (the fans go back to the driver) and removes what the installer and the app set up:
  the Program Files folder, the Start menu entry, the Start with Windows task and the notification registration.
  Your settings, learned data and diagnostic logs stay; the script says where.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File tools\install.ps1
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File tools\install.ps1 -Uninstall
#>
param(
    [string]$Source64,      # internal: the published folder, base64 (UTF-16): a path can't break out of it
    [string]$ManifestHash,  # internal: SHA-256 of the build's manifest, which the elevated half checks the copy against
    [switch]$Elevated,
    [switch]$Uninstall
)
$ErrorActionPreference = 'Stop'
$staging = Join-Path $env:ProgramFiles 'ReTweak.install'
$manifestName = 'install-manifest.txt'

# Runs this script elevated from the text read at start ($MyInvocation), never from the file again: the file is in
# your folder, and could be replaced while the UAC prompt is up (audit, 2026-11-01).
$scriptText = $MyInvocation.MyCommand.ScriptContents
function Start-Elevated([string]$arguments) {
    # Without its comments (found by PowerShell's own parser, so nothing in a string is touched): they're half the
    # script, and the whole command must fit on one command line.
    $tokens = $null; $errors = $null
    [void][Management.Automation.Language.Parser]::ParseInput($scriptText, [ref]$tokens, [ref]$errors)
    $code = $scriptText
    foreach ($t in @($tokens | Where-Object Kind -eq 'Comment' | Sort-Object { $_.Extent.StartOffset } -Descending)) {
        $code = $code.Remove($t.Extent.StartOffset, $t.Extent.EndOffset - $t.Extent.StartOffset)
    }
    # Modules only from PowerShell's own folder: the default path starts with your Documents\WindowsPowerShell\Modules, and
    # a ScheduledTasks (or any auto-loaded) module planted there would run elevated (review, 2026-11-03).
    $command = "`$env:PSModulePath = `"`$PSHOME\Modules`"`n& {`n$code`n} $arguments"
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($command))
    # A command line holds 32767 characters: fail here, clearly, rather than inside Start-Process (24,476 at 9,011 of script).
    if ($encoded.Length -gt 32000) { throw "The installer grew too long to pass to the elevated half ($($encoded.Length) characters)." }
    # By full path: a bare name could find a powershell.exe planted in the folder this runs from, and run it elevated.
    $powershell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    # Not -Wait: it also waits for every process the elevated half starts, and that starts ReTweak, which keeps running.
    $p = Start-Process $powershell -Verb RunAs -PassThru -ArgumentList @('-NoProfile', '-EncodedCommand', $encoded)
    $p.WaitForExit()
    return $p.ExitCode
}
$target = Join-Path $env:ProgramFiles 'ReTweak'
$shortcut = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\ReTweak.lnk'

if (-not $Elevated -and $Uninstall) {
    Write-Host "Uninstalling ReTweak (Windows will ask for administrator rights)..."
    $code = Start-Elevated '-Elevated -Uninstall'
    if ($code -ne 0) { throw "Uninstall failed (exit code $code); see the messages above." }
    Write-Host "Uninstalled. Settings and learned data are still in $env:LOCALAPPDATA\ReTweak, logs in $env:ProgramData\ReTweak; delete those folders too if you want them gone."
    exit 0
}

if (-not $Elevated) {
    $repo = Split-Path -Parent $PSScriptRoot
    $publish = Join-Path $repo 'artifacts\publish'
    Write-Host "Building ReTweak (Release, self-contained)..."
    if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }
    # The CLI too, into the same folder (as the Linux packages do): --curve-report, --license and the rest from the
    # installed copy, under the same admin-only folder and manifest.
    foreach ($project in 'ReTweak.App', 'ReTweak.Cli') {
        & dotnet publish (Join-Path $repo "src\$project") -c Release -r win-x64 --self-contained true -o $publish -nologo -v q
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish of $project failed ($LASTEXITCODE)." }
    }
    foreach ($exe in 'ReTweak.exe', 'ReTweak.Cli.exe') {
        if (-not (Test-Path (Join-Path $publish $exe))) { throw "The build has no $exe." }
    }
    # Every file's hash, right after the build: the elevated half installs only a copy that matches.
    $manifest = Join-Path $publish $manifestName
    Get-ChildItem $publish -Recurse -File -Force | Where-Object Name -ne $manifestName | ForEach-Object {
        "$((Get-FileHash $_.FullName -Algorithm SHA256).Hash)  $($_.FullName.Substring($publish.Length + 1))"
    } | Sort-Object | Set-Content $manifest -Encoding UTF8
    $hash = (Get-FileHash $manifest -Algorithm SHA256).Hash
    Write-Host "Installing to $target (Windows will ask for administrator rights)..."
    $code = Start-Elevated "-Elevated -Source64 $([Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($publish))) -ManifestHash $hash"
    if ($code -ne 0) { throw "Install failed (exit code $code); see the messages above." }
    Write-Host "Installed. ReTweak is running from $target."
    exit 0
}

# ---- elevated half ----
try {
    $Source = if ($Source64) { [Text.Encoding]::Unicode.GetString([Convert]::FromBase64String($Source64)) } else { $null }
    if (-not $Uninstall -and -not (Test-Path (Join-Path $Source 'ReTweak.exe'))) { throw "No build at $Source." }

    # Close a running ReTweak the way its tray menu does, so it hands the fans back first.
    Add-Type -Namespace ReTweakInstall -Name Native -MemberDefinition @'
[DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string c, string n);
[DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
'@
    $tray = [ReTweakInstall.Native]::FindWindow('ReTweak.TrayWindow', [NullString]::Value)
    if ($tray -ne [IntPtr]::Zero) {
        Write-Host "Closing the running ReTweak..."
        [void][ReTweakInstall.Native]::PostMessage($tray, 0x8003, [IntPtr]::Zero, [IntPtr]::Zero)
    }
    for ($i = 0; $i -lt 60 -and (Get-Process ReTweak -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Milliseconds 500 }
    if (Get-Process ReTweak -ErrorAction SilentlyContinue) { throw "ReTweak is still running; exit it from the tray icon and run the installer again." }
    # The installed CLI too: its open exe made the copy fail half done (or the uninstall leave it). Not closed here: a
    # --run or --fan holds the fans, and killing it would leave them at a manual speed (review, 2026-11-20).
    if (Get-Process ReTweak.Cli -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$target\*" }) {
        throw "The installed ReTweak.Cli is running; stop it (Ctrl+C) and run the installer again."
    }

    if ($Uninstall) {
        if (Test-Path $staging) {
            if ((Get-Item $staging -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "$staging is a link; not deleting through it." }
            Remove-Item $staging -Recurse -Force
        }
        # Not schtasks /Query: Windows PowerShell 5.1 turns its "not found" on stderr into a terminating error here
        # (ErrorActionPreference Stop), so uninstall failed whenever Start with Windows was off.
        if (Get-ScheduledTask -TaskName ReTweak -TaskPath '\' -ErrorAction SilentlyContinue) {
            Unregister-ScheduledTask -TaskName ReTweak -TaskPath '\' -Confirm:$false
            Write-Host "Removed Start with Windows."
        }
        if (Test-Path $shortcut) { Remove-Item $shortcut; Write-Host "Removed the Start menu entry." }
        if (Test-Path $target) {
            if ((Get-Item $target -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "$target is a link; not deleting through it." }
            Remove-Item $target -Recurse -Force
            Write-Host "Removed $target."
        }
        # The notification registration builds before the Avalonia switch made (taskbar identity, toast icon). HKCU is the
        # account that ran the script. shortcut: an admin elevating as a different account leaves it, under that user.
        $byExe = 'HKCU:\Software\Classes\AppUserModelId\' + ((Join-Path $target 'ReTweak.exe') -replace '\\', '.')
        if (Test-Path $byExe) {
            $guid = (Get-ItemProperty $byExe).NotificationGUID
            Remove-Item $byExe -Recurse
            if ($guid) { Remove-Item "HKCU:\Software\Classes\AppUserModelId\$guid" -Recurse -ErrorAction SilentlyContinue }
            Write-Host "Removed the notification registration."
        }
        exit 0
    }

    # Only administrators (and the system) may change this folder: no other account may write, delete, change
    # permissions or take ownership, and its owner is one of them (an owner can always change the permissions).
    function Assert-AdminOnly([string]$path) {
        $acl = Get-Acl $path
        # Any right that changes the folder or what's in it: write/append data, attributes, delete, delete children,
        # change permissions, take ownership, and GENERIC_WRITE / GENERIC_ALL (inherited entries use those).
        $changeMask = 0x2 -bor 0x4 -bor 0x10 -bor 0x40 -bor 0x100 -bor 0x10000 -bor 0x40000 -bor 0x80000 -bor 0x40000000 -bor 0x10000000
        # By SID, not name: account names are translated on non-English Windows ("VORDEFINIERT\Administratoren").
        # SYSTEM, Administrators, TrustedInstaller, CREATOR OWNER, ALL (RESTRICTED) APPLICATION PACKAGES.
        $trusted = 'S-1-5-18', 'S-1-5-32-544', 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464', 'S-1-3-0', 'S-1-15-2-1', 'S-1-15-2-2'
        $writers = $acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier]) | Where-Object {
            $_.AccessControlType -eq 'Allow' -and (([int64][int]$_.FileSystemRights) -band $changeMask) -and $trusted -notcontains $_.IdentityReference.Value }
        if ($writers) {
            $who = $writers | ForEach-Object { try { $_.IdentityReference.Translate([Security.Principal.NTAccount]).Value } catch { $_.IdentityReference.Value } } | Select-Object -Unique
            throw "$path can be changed by $($who -join ', '); fix its permissions or delete it, then run again."
        }
        $owner = $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value
        if ('S-1-5-18', 'S-1-5-32-544', 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464' -notcontains $owner) {
            throw "$path is owned by $owner, not by administrators; delete it, then run again."
        }
    }

    # Program Files inherits an admin-only ACL; a folder someone pre-created with other rights is refused.
    if (Test-Path $target) {
        $item = Get-Item $target -Force
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "$target is a link; remove it and try again." }
    } else { New-Item -ItemType Directory -Path $target | Out-Null }
    Assert-AdminOnly $target

    # Staged first in an admin-only folder (Program Files' ACL), and checked there: nothing running as you can change a
    # file between the check and the install.
    if (Test-Path $staging) {
        if ((Get-Item $staging -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "$staging is a link; remove it and try again." }
        Remove-Item $staging -Recurse -Force
    }
    New-Item -ItemType Directory -Path $staging | Out-Null
    Assert-AdminOnly $staging # inherited from Program Files; refused if that root lets others in
    Write-Host "Checking the build..."
    & "$env:SystemRoot\System32\robocopy.exe" $Source $staging /E /R:5 /W:2 /NJH /NJS /NP /NFL /NDL | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "Copy failed (robocopy $LASTEXITCODE)." }
    $stagedManifest = Join-Path $staging $manifestName
    if (-not $ManifestHash -or -not (Test-Path $stagedManifest) -or (Get-FileHash $stagedManifest -Algorithm SHA256).Hash -ne $ManifestHash) {
        throw "The build's manifest changed after it was built; not installing."
    }
    $expected = @(Get-Content $stagedManifest)
    $actual = @(Get-ChildItem $staging -Recurse -File -Force | Where-Object Name -ne $manifestName | ForEach-Object {
        "$((Get-FileHash $_.FullName -Algorithm SHA256).Hash)  $($_.FullName.Substring($staging.Length + 1))"
    } | Sort-Object)
    if ($expected.Count -eq 0 -or (Compare-Object $expected $actual)) { throw "The build changed after it was built; not installing." }

    Write-Host "Copying..."
    & "$env:SystemRoot\System32\robocopy.exe" $staging $target /MIR /XF $manifestName /R:5 /W:2 /NJH /NJS /NP /NFL /NDL | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "Copy failed (robocopy $LASTEXITCODE)." }
    Remove-Item $staging -Recurse -Force

    # Start menu, for all users: that folder is admin-only too, so nothing running as you can repoint the shortcut.
    # Opening it while ReTweak runs in the tray brings that window up (single instance).
    $exe = Join-Path $target 'ReTweak.exe'
    $lnk = (New-Object -ComObject WScript.Shell).CreateShortcut($shortcut)
    $lnk.TargetPath = $exe
    $lnk.WorkingDirectory = $target
    $lnk.IconLocation = "$exe,0"
    $lnk.Description = 'GPU monitoring, connector safety and fan control'
    $lnk.Save()

    Write-Host "Starting ReTweak from $target..."
    # Through Start with Windows' task when it runs this copy: started here, it inherits the caller's environment, and from a
    # sandboxed or packaged shell that was a stale %LocalAppData% (old settings, connector cut off) until a restart (2026-11-23).
    $task = Get-ScheduledTask -TaskName ReTweak -TaskPath '\' -ErrorAction SilentlyContinue
    if ($task -and $task.Actions[0].Execute -eq $exe) { Start-ScheduledTask -TaskName ReTweak -TaskPath '\' }
    else { Start-Process $exe -ArgumentList '--minimized' }
    exit 0
}
catch {
    Write-Host "ERROR: $($_.Exception.Message)" -ForegroundColor Red
    Read-Host "Press Enter to close"
    exit 1
}
