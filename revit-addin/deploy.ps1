# Revit 애드인 빌드·배포 (Windows PowerShell 5.1)
#   powershell -ExecutionPolicy Bypass -File revit-addin\deploy.ps1
# 1) Revit이 꺼져 있는지 확인 (켜져 있으면 DLL이 잠겨 덮어쓰기 실패)
# 2) Revit 버전을 명시해 빌드하고 결과물 경로가 그 버전 폴더인지 확인
# 3) %APPDATA%\Autodesk\Revit\Addins\<버전>\SillimFlood\ 로 복사, .addin의 <Assembly>가 그 파일을 가리키게 작성
# 4) 배포된 DLL이 방금 빌드한 것과 같은지(해시) + 새 명령 클래스 이름이 실제로 들어 있는지 확인
param([string]$RevitVersion = "2027")
$ErrorActionPreference = "Stop"
$proj = Join-Path $PSScriptRoot "SillimFlood\SillimFlood.csproj"

$running = Get-Process -Name "Revit" -ErrorAction SilentlyContinue
if ($running) { throw "Revit이 실행 중입니다 (PID $($running.Id -join ', ')). Revit을 완전히 끈 뒤 다시 실행하세요." }

dotnet build $proj -c Release "-p:RevitVersion=$RevitVersion"
if ($LASTEXITCODE -ne 0) { throw "빌드 실패" }
$built = Join-Path $PSScriptRoot "SillimFlood\bin\Revit$RevitVersion\SillimFlood.dll"
if (-not (Test-Path $built)) { throw "빌드 결과물이 Revit$RevitVersion 폴더에 없음: $built (다른 버전으로 빌드됐을 수 있음)" }
$apiDir = (dotnet msbuild $proj -getProperty:RevitDir "-p:RevitVersion=$RevitVersion").Trim()
Write-Host "빌드 확인: $built (참조 API: $apiDir)"

$addins = Join-Path $env:APPDATA "Autodesk\Revit\Addins\$RevitVersion"
$dest = Join-Path $addins "SillimFlood"
New-Item -ItemType Directory -Force $dest | Out-Null
Copy-Item $built $dest -Force
$pdb = [IO.Path]::ChangeExtension($built, ".pdb")
if (Test-Path $pdb) { Copy-Item $pdb $dest -Force }
$deployed = Join-Path $dest "SillimFlood.dll"

$manifest = @"
<?xml version="1.0" encoding="utf-8"?>
<RevitAddIns>
  <AddIn Type="Application">
    <Name>SillimFlood</Name>
    <Assembly>$deployed</Assembly>
    <AddInId>6E1F3B2A-5C1D-4E7A-9B3F-2D8C4A1F7E01</AddInId>
    <FullClassName>SillimFlood.App</FullClassName>
    <VendorId>SillimFlood</VendorId>
    <VendorDescription>신림동 반지하 침수 위험 — 웹 동기화</VendorDescription>
  </AddIn>
</RevitAddIns>
"@
$addinPath = Join-Path $addins "SillimFlood.addin"
[IO.File]::WriteAllText($addinPath, $manifest, (New-Object Text.UTF8Encoding($true)))

# --- 배포 검증 (빌드 성공 + 복사 성공만 믿지 않는다)
[xml]$x = Get-Content $addinPath -Encoding UTF8
$asm = $x.RevitAddIns.AddIn.Assembly
if ($asm -ne $deployed -or -not (Test-Path $asm)) { throw ".addin의 Assembly 경로가 배포 파일과 다름: $asm" }
$h1 = (Get-FileHash $built).Hash; $h2 = (Get-FileHash $deployed).Hash
if ($h1 -ne $h2) { throw "배포된 DLL이 방금 빌드한 것과 다름 ($h1 vs $h2)" }
$bytes = [IO.File]::ReadAllBytes($deployed)
$text = [Text.Encoding]::UTF8.GetString($bytes)
foreach ($name in @("ImportCommand", "ExportCommand", "FamilyFactory", "SharedParams")) {
  if (-not $text.Contains($name)) { throw "배포된 DLL에 $name 이(가) 없음 — 엉뚱한 빌드가 배포됨" }
}
Write-Host "배포 완료: $deployed"
Write-Host "  .addin: $addinPath"
Write-Host "  해시 일치, 명령 클래스 확인. 이제 Revit $RevitVersion 을 켜고 리본 [침수위험] 탭이 보이는지 확인하세요."
Write-Host "  로그: $env:APPDATA\SillimFlood\logs\"
