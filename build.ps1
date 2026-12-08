param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot 'dist'),
    [string]$PackagePath,
    [string]$ReferenceAssemblyDirectory
)

$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET/Framework/v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
if (-not $ReferenceAssemblyDirectory) {
    $programFiles = ${env:ProgramFiles(x86)}
    if (-not $programFiles) { $programFiles = $env:ProgramFiles }
    $ReferenceAssemblyDirectory = Join-Path $programFiles 'Reference Assemblies/Microsoft/Framework/.NETFramework/v4.7.2'
}
$referencePath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ReferenceAssemblyDirectory)
$frameworkList = Join-Path $referencePath 'RedistList/FrameworkList.xml'
if (-not (Test-Path -LiteralPath $frameworkList -PathType Leaf) -or
    ([xml][IO.File]::ReadAllText($frameworkList)).FileList.Name -cne '.NET Framework 4.7.2') {
    throw 'The .NET Framework 4.7.2 reference assemblies are required. Set -ReferenceAssemblyDirectory to the v4.7.2 reference directory.'
}
$references = 'mscorlib.dll', 'System.dll', 'System.Core.dll', 'System.Windows.Forms.dll', 'System.Drawing.dll',
    'System.IO.Compression.dll', 'System.Runtime.Serialization.dll', 'System.Xml.dll' | ForEach-Object {
    $assembly = Join-Path $referencePath $_
    if (-not (Test-Path -LiteralPath $assembly -PathType Leaf)) { throw "Missing .NET Framework 4.7.2 reference: $assembly" }
    "/reference:$assembly"
}
$out = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
New-Item -ItemType Directory -Path $out -Force | Out-Null
$exe = Join-Path $out 'WorkLogLite.exe'
$icon = Join-Path $PSScriptRoot 'WorkLogLite.ico'
$manifest = Join-Path $PSScriptRoot 'app.manifest'
$sources = 'Program.cs', 'WorkStore.cs', 'MainWindow.cs', 'MainWindow.Backup.cs', 'MainWindow.Reports.cs', 'MainWindow.Desktop.cs', 'Sqlite.cs', 'WorkDatabase.cs', 'WorkDatabase.Exchange.cs', 'ExchangeData.cs', 'ExchangePackage.cs', 'ExchangeImport.cs', 'BackupCatalog.cs' | ForEach-Object { Join-Path $PSScriptRoot $_ }
& $compiler /nologo /noconfig /nostdlib+ /langversion:5 /codepage:65001 /target:winexe /optimize+ "/out:$exe" "/win32icon:$icon" "/win32manifest:$manifest" @references @sources
if ($LASTEXITCODE -ne 0) { throw "编译失败 ($LASTEXITCODE)" }
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'app.config') -Destination "$exe.config" -Force
if ($PackagePath) {
    $files = @($exe, "$exe.config")
    foreach ($name in '使用说明.txt', '升级与数据恢复说明.txt', '版本更新记录.txt') {
        $source = Join-Path (Join-Path $PSScriptRoot 'release') $name
        $destination = Join-Path $out $name
        $content = [IO.File]::ReadAllText($source) -replace '\r?\n', "`r`n"
        [IO.File]::WriteAllText($destination, $content, [Text.UTF8Encoding]::new($true))
        $files += $destination
    }
    Compress-Archive -LiteralPath $files -DestinationPath $PackagePath -Force
}
