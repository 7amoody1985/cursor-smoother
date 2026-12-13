# Cursor Smoother launcher: compiles src\Core.cs + src\App.cs in memory and runs the tray app.
# No .exe involved, so Smart App Control / antivirus rules for unsigned programs don't get in the way.
# Start it with "Start Cursor Smoother.cmd" (no console window, even with Windows Terminal as default), or:
#   powershell -NoProfile -STA -ExecutionPolicy RemoteSigned -File .\CursorSmoother.ps1 [-Duration seconds]
param([int]$Duration = 0)

$ErrorActionPreference = 'Stop'
$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
Add-Type -AssemblyName System.Windows.Forms, System.Drawing

try {
    $src = (Get-Content (Join-Path $dir 'src\Core.cs') -Raw) + "`n" + (Get-Content (Join-Path $dir 'src\App.cs') -Raw)
    Add-Type -TypeDefinition $src -Language CSharp -ReferencedAssemblies System.Windows.Forms, System.Drawing
} catch {
    [System.Windows.Forms.MessageBox]::Show("Cursor Smoother could not start:`n`n$($_.Exception.Message)", 'Cursor Smoother') | Out-Null
    exit 1
}

[CursorSmoother.Program]::StartupCommand =
    "conhost.exe --headless powershell.exe -NoProfile -STA -WindowStyle Hidden -ExecutionPolicy RemoteSigned -File `"$(Join-Path $dir 'CursorSmoother.ps1')`""

$appArgs = @()
if ($Duration -gt 0) { $appArgs = @('--duration', "$Duration") }
exit [CursorSmoother.Program]::Main([string[]]$appArgs)
