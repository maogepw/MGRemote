# 用 .NET Framework 的 TypeLibConverter 从 mstscax.dll 注册的类型库生成本地 interop（MSTSCLib.dll）。
# 生成一次后提交到 src/MGRemote.App/libs/，构建不再依赖外部工具。
param([string]$OutDir)
$ErrorActionPreference = 'Stop'
if (-not $OutDir) { $OutDir = Join-Path $PSScriptRoot '..\src\MGRemote.App\libs' }
New-Item -ItemType Directory -Force $OutDir | Out-Null

Add-Type -TypeDefinition @'
using System;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

public static class TlbLoader {
    [DllImport("oleaut32.dll", PreserveSig = false)]
    public static extern void LoadRegTypeLib(ref Guid rguid, ushort wVerMajor, ushort wVerMinor, uint lcid, out ITypeLib ppTLib);
}

public class ImporterSink : System.Runtime.InteropServices.ITypeLibImporterNotifySink {
    public void ReportEvent(System.Runtime.InteropServices.ImporterEventKind kind, int index, string message) { }
    public Assembly ResolveRef(object siteContext) {
        foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies()) {
            if (asm.GetName().Name == siteContext as string) return asm;
        }
        return null;
    }
}
'@

$guid = [Guid]"8c11efa1-92c3-11d1-bc1e-00c04fa31489"
$tlib = $null
[TlbLoader]::LoadRegTypeLib([ref]$guid, 1, 0, 0, [ref]$tlib)

# 规范化为绝对路径（含 .. 的相对路径会被 AssemblyBuilder 按进程 cwd 解析，导致文件写到别处）
$out = [IO.Path]::GetFullPath((Join-Path $OutDir 'MSTSCLib.dll'))
Remove-Item $out -ErrorAction SilentlyContinue
$conv = New-Object System.Runtime.InteropServices.TypeLibConverter
$flags = [int]([System.Runtime.InteropServices.TypeLibImporterFlags]::PluggableOle)
$ab = $conv.ConvertTypeLibToAssembly($tlib, $out, $flags, (New-Object ImporterSink), $null, $null, $false)
if (-not (Test-Path -LiteralPath $out)) {
    # TypeLibConverter 只创建 AssemblyBuilder 不落盘；Save() 只接受纯文件名（不含路径），
    # 相对路径按进程工作目录解析，因此临时切换 [IO.Directory]::CurrentDirectory 到输出目录。
    $prevCwd = [IO.Directory]::GetCurrentDirectory()
    try {
        [IO.Directory]::SetCurrentDirectory($OutDir)
        $ab.Save([IO.Path]::GetFileName($out))
    } finally {
        # 进程 cwd 位于其他盘时 GetCurrentDirectory 会返回空串，此时不恢复（保持输出目录即可）
        if (-not [string]::IsNullOrWhiteSpace($prevCwd)) { [IO.Directory]::SetCurrentDirectory($prevCwd) }
    }
}
if (-not (Test-Path -LiteralPath $out)) { Write-Host "FAILED: file not written to $out"; exit 2 }
Write-Host "GENERATED: $out size=$((Get-Item -LiteralPath $out).Length)"

# 自检：确认 MsRdpClient10a coclass 与事件、关键设置成员
# 注意：PS5 中 [Reflection.Assembly] 短名解析不可靠，必须用全名并按字节加载
$asm = [System.Reflection.Assembly]::Load([System.IO.File]::ReadAllBytes($out))
$t = $asm.GetTypes() | Where-Object { $_.IsClass -and $_.Name -match '^MsRdpClient10a' } | Select-Object -First 1
if (-not $t) { Write-Host 'NO COCLASS FOUND'; exit 1 }
Write-Host "COCLASS: $($t.FullName)"
$t.GetEvents() | ForEach-Object { Write-Host "EVT: $($_.Name)" }
$kw = 'Password|Cred|Redirect|Bitmap|Reconnect|Audio|Authentication|Security|Scale|FullScreen|SmartSizing|Server|SendCtrlAltDel|Property|Desktop|GetBitmap|KeepAlive|ClearText'
Write-Host '--- coclass props (filtered) ---'
$t.GetProperties() | Where-Object { $_.Name -match $kw } | ForEach-Object { Write-Host "PROP: $($_.Name) : $($_.PropertyType.Name)" }
Write-Host '--- coclass methods (filtered) ---'
$t.GetMethods() | Where-Object { ($_.Name -match $kw) -and (-not $_.IsSpecialName) } | ForEach-Object { Write-Host "METH: $($_.Name)" }
