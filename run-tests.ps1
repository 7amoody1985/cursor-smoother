# Runs the Cursor Smoother tests (compiled in memory, like the launcher).
#   -Mode --offline   smoothing math with simulated input (default)
#   -Mode --live      drives the real cursor on the main screen for a few seconds: keep your hands off the mouse
# Run with: powershell -NoProfile -STA -ExecutionPolicy RemoteSigned -File .\run-tests.ps1 [-Mode --live]
param([string]$Mode = '--offline')

$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
$src = (Get-Content (Join-Path $dir 'src\Core.cs') -Raw) + "`n" + (Get-Content (Join-Path $dir 'src\Tests.cs') -Raw)
$src = $src -replace 'static int Main\(', 'public static int Main(' -replace 'static class Tests', 'public static class Tests'
Add-Type -TypeDefinition $src -Language CSharp
exit [CursorSmoother.Tests]::Main(@($Mode))
