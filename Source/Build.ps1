param([switch]$Test)
$ErrorActionPreference = 'Stop'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (!(Test-Path -LiteralPath $compiler)) {
    $compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe'
}
if (!(Test-Path -LiteralPath $compiler)) { throw '.NET Framework C# compiler is unavailable.' }
Push-Location -LiteralPath $PSScriptRoot
try {
    $options = @('/nologo', '/codepage:65001', '/warnaserror+', '/optimize+', '/reference:System.Windows.Forms.dll', '/reference:System.Drawing.dll')
    & $compiler @options /target:winexe /out:USBRefresh.exe Engine.cs MainWindow.cs
    if ($LASTEXITCODE) { throw "Application build failed ($LASTEXITCODE)." }
    if ($Test) {
        & $compiler @options /target:exe /main:Tests /out:USBRefresh.Tests.exe Engine.cs MainWindow.cs Tests.cs
        if ($LASTEXITCODE) { throw "Test build failed ($LASTEXITCODE)." }
        $fixture = Join-Path ([IO.Path]::GetTempPath()) ('USBRefresh-tests-' + [Guid]::NewGuid().ToString('N'))
        & '.\USBRefresh.Tests.exe' $fixture
        if ($LASTEXITCODE) { throw "Tests failed ($LASTEXITCODE). Fixtures: $fixture" }
        Write-Output "Fixtures: $fixture"
    }
} finally {
    Pop-Location
}
