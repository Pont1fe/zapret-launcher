# LoadFile derives Paths.Root from the copied EXE and locks it until the process exits.
param([Parameter(Mandatory)][string]$TestScript, [string[]]$TestArgs)
$ErrorActionPreference = 'Stop'
$temp = [IO.Path]::GetTempPath()
# .NET Framework LoadFile interprets a hash in a sandbox directory as a URI fragment.
if ($temp.Contains('#')) {
    $temp = [IO.Directory]::CreateDirectory((Join-Path $PSScriptRoot '..\obj\testruns')).FullName
}
$directory = Join-Path $temp ('zl-tests-' + [Guid]::NewGuid().ToString('N'))
# Only clean up a directory this invocation managed to create. Never reuse a previous run.
$run = New-Item -ItemType Directory -Path $directory
try {
    $engine = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    & $engine -NoProfile -STA -ExecutionPolicy Bypass -File $TestScript -TestRoot $run.FullName @TestArgs
    $code = $LASTEXITCODE
}
finally {
    for ($attempt = 0; ; $attempt++) {
        try { [IO.Directory]::Delete($run.FullName, $true); break }
        catch [IO.IOException], [UnauthorizedAccessException] {
            if ($attempt -ge 5) { throw }
            Start-Sleep -Milliseconds 200
        }
    }
}
exit $code
