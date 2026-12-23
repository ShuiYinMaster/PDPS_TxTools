# Example: .\tools\Test-JsonCompatibility.ps1 -Plugin $plugin -JsonDll $hostJson,$buildJson -CecilDll $cecil -PsDir $sdk
# Mono.Cecil.dll ships with Visual Studio in Common7\IDE\Extensions\TestPlatform\Extensions.
param(
    [Parameter(Mandatory)][string]$Plugin,
    [Parameter(Mandatory)][string[]]$JsonDll,
    [Parameter(Mandatory)][string]$PsDir,
    [Parameter(Mandatory)][string]$CecilDll
)
$ErrorActionPreference = 'Stop'
$PsDir = (Get-Item -LiteralPath $PsDir).FullName
$Plugin = (Get-Item -LiteralPath $Plugin).FullName
[void][Reflection.Assembly]::LoadFrom((Get-Item -LiteralPath $CecilDll).FullName)
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$scratch = [IO.Directory]::CreateDirectory((Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N'))))
try {
    $pass = 0
    foreach ($path in $JsonDll) {
        $json = Get-Item -LiteralPath $path
        $resolver = [Mono.Cecil.DefaultAssemblyResolver]::new()
        foreach ($dir in $resolver.GetSearchDirectories()) { $resolver.RemoveSearchDirectory($dir) }
        $resolver.AddSearchDirectory($json.DirectoryName)
        $parameters = [Mono.Cecil.ReaderParameters]::new()
        $parameters.AssemblyResolver = $resolver
        $module = [Mono.Cecil.ModuleDefinition]::ReadModule($Plugin, $parameters)
        try {
            $refs = @($module.GetMemberReferences() | Where-Object { $_.DeclaringType.Scope.Name -eq 'Newtonsoft.Json' })
            if (!$refs.Count) { throw 'No Json.NET references found' }
            foreach ($ref in $refs) {
                $resolved = $ref.Resolve()
                if (!$resolved -or $resolved.Module.FileName -ne $json.FullName) { throw "Unavailable in $path - $ref" }
            }
            Write-Output "PASS $($refs.Count) member references - Json.NET $($json.VersionInfo.FileVersion)"
        }
        finally { $module.Dispose(); $resolver.Dispose() }

        # Use a separate .NET Framework process. All 13.0.x DLLs share one assembly identity.
        $dir = $scratch.CreateSubdirectory([string]$pass).FullName
        $exe = Join-Path $dir 'JsonSettingsProbe.exe'
        Copy-Item -LiteralPath $json.FullName -Destination $dir
        & $csc /nologo /codepage:65001 "/out:$exe" "/reference:$($json.FullName)" "$PSScriptRoot\JsonSettingsProbe.cs"
        if ($LASTEXITCODE) { throw 'Probe compile failed' }
        & $exe $Plugin $scratch.FullName $pass $PsDir
        if ($LASTEXITCODE) { throw "Settings probe failed for $path" }
        $pass++
    }
}
finally {
    if ($scratch.Parent.FullName -eq [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') -and $scratch.Name -match '^[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $scratch.FullName -Recurse -Force
    }
}
