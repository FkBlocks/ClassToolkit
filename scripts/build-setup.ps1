param(
    [Parameter(Mandatory = $true)]
    [string]$Version
)

$ErrorActionPreference = "Stop"

$stopwatch = [System.Diagnostics.Stopwatch]::StartNew()
try {

$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

$publish = Join-Path $root "publish"
$dist = Join-Path $root "dist"

Remove-Item $publish -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item $dist -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Path $publish, $dist | Out-Null

# 主程序
dotnet publish "ClassToolkit\ClassToolkit.csproj" `
    -c Release -r win-x64 --self-contained false `
    "-p:Version=$Version" `
    -o $publish

if ($LASTEXITCODE -ne 0) { throw "主程序发布失败，退出码 $LASTEXITCODE" }

# 主项目里如果还保留旧的发布 Target，可能会先往 publish\Tools 复制一份旧输出；
# 这里清空后由下面的显式发布结果为准。
Remove-Item (Join-Path $publish "Tools") -Recurse -Force -ErrorAction SilentlyContinue

# 内置工具
$tools = "RandomName", "CountDown", "VolumeControl", "PPTService", "Settings"
foreach ($tool in $tools) {
    $out = Join-Path $publish "Tools\ClassToolkit.$tool"
    dotnet publish "ClassToolkit.$tool\ClassToolkit.$tool.csproj" `
        -c Release -r win-x64 --self-contained false `
        "-p:Version=$Version" `
        -o $out

    if ($LASTEXITCODE -ne 0) { throw "$tool 发布失败，退出码 $LASTEXITCODE" }

    $toolExe = Join-Path $out "ClassToolkit.$tool.exe"
    if (-not (Test-Path $toolExe)) { throw "未找到工具输出：$toolExe" }
}

# 发布包不携带运行期生成的用户数据
Remove-Item (Join-Path $publish "data") -Recurse -Force -ErrorAction SilentlyContinue
Get-ChildItem $publish -Recurse -File |
    Where-Object { $_.Extension -in ".log", ".tmp", ".bak" } |
    Remove-Item -Force -ErrorAction SilentlyContinue

$isccCandidates = @(
    (Join-Path ${env:ProgramFiles(x86)} "Inno Setup 6\ISCC.exe"),
    (Join-Path $env:ProgramFiles "Inno Setup 6\ISCC.exe")
)
$iscc = $isccCandidates | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1

if (-not $iscc) {
    throw "未找到 Inno Setup 6 编译器 ISCC.exe，请先安装 Inno Setup 6：https://jrsoftware.org/isinfo.php"
}

Push-Location $root
try {
    & $iscc "installer\ClassToolkit.iss" "/DMyAppVersion=$Version"
    if ($LASTEXITCODE -ne 0) { throw "ISCC 编译失败，退出码 $LASTEXITCODE" }
}
finally {
    Pop-Location
}

$setup = Join-Path $dist "ClassToolkit-Setup-$Version.exe"
if (-not (Test-Path $setup)) { throw "安装包未生成：$setup" }

# 如果构建目录带低完整性标签，ISCC 新生成的文件会继承该标签。
# Windows 会以低完整性启动 Setup.exe，导致它无法在 %TEMP% 创建 is-*.tmp（Error 5）。
icacls $setup /setintegritylevel M | Out-Null
if ($LASTEXITCODE -ne 0) {
    Write-Warning "未能把安装包完整性级别设为 Medium，请手动执行：icacls `"$setup`" /setintegritylevel M"
}

$hash = (Get-FileHash $setup -Algorithm SHA256).Hash.ToLowerInvariant()

Write-Host ""
Write-Host "安装包：$setup"
Write-Host "SHA256：$hash"

}
finally {
    $stopwatch.Stop()
    Write-Host ""
    Write-Host ("总用时：{0}（{1:N1} 秒）" -f $stopwatch.Elapsed.ToString("hh\:mm\:ss"), $stopwatch.Elapsed.TotalSeconds)
}
