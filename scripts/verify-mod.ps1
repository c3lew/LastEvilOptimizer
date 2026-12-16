param(
    [string]$GameDir = "C:\Program Files (x86)\Steam\steamapps\common\LastEvil",
    [string]$UmmDir = "",
    [string]$ModDll = ""
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
if (-not $ModDll) {
    $ModDll = Join-Path $repoRoot "src\LastEvilOptimizer\bin\Release\LastEvilOptimizer.dll"
}
$managed = Join-Path $GameDir "LastEvil_Data\Managed"

if (-not $UmmDir) {
    $candidates = @(
        (Join-Path $managed "UnityModManager"),
        "C:\Program Files (x86)\Steam\steamapps\workshop\content\823910\2682032040\files\0.22.15.0\UMM",
        "C:\Program Files (x86)\Steam\steamapps\workshop\content\823910\2682032040\files\0.24.0.0\UMM"
    )
    foreach ($c in $candidates) {
        if (Test-Path (Join-Path $c "UnityModManager.dll")) { $UmmDir = $c; break }
    }
}
if (-not $UmmDir) { throw "Could not find UnityModManager.dll. Pass -UmmDir explicitly." }

Write-Host "Verifying $ModDll against:"
Write-Host "  Managed: $managed"
Write-Host "  UMM:     $UmmDir"

$loading = New-Object "System.Collections.Generic.HashSet[string]"
$loaded  = @{}
$resolveHandler = [System.ResolveEventHandler]{
    param($s, $e)
    $shortName = (New-Object System.Reflection.AssemblyName($e.Name)).Name
    if ($loaded.ContainsKey($shortName)) { return $loaded[$shortName] }
    if ($shortName -eq "mscorlib" -or $shortName.StartsWith("System")) { return $null }
    if (-not $loading.Add($shortName)) { return $null }
    try {
        foreach ($dir in @($managed, $UmmDir)) {
            $p = Join-Path $dir ($shortName + ".dll")
            if (Test-Path $p) {
                $asm = [System.Reflection.Assembly]::LoadFrom($p)
                $loaded[$shortName] = $asm
                return $asm
            }
        }
        return $null
    } finally { [void]$loading.Remove($shortName) }
}
[System.AppDomain]::CurrentDomain.add_AssemblyResolve($resolveHandler)
try {

$harmonyAsm = [System.Reflection.Assembly]::LoadFrom((Join-Path $UmmDir "0Harmony.dll"))
$ummAsm     = [System.Reflection.Assembly]::LoadFrom((Join-Path $UmmDir "UnityModManager.dll"))
$modAsm     = [System.Reflection.Assembly]::LoadFrom($ModDll)

foreach ($r in $modAsm.GetReferencedAssemblies()) {
    if ($r.Name -eq "System.Runtime" -or $r.Name -eq "netstandard") {
        throw "Unexpected assembly reference for Unity 2019.4 Mono: $($r.Name) v$($r.Version)"
    }
}

$infoPath = Join-Path $repoRoot "src\LastEvilOptimizer\Info.json"
$info = Get-Content $infoPath -Raw | ConvertFrom-Json
$parts = $info.EntryMethod.Split(".")
$methodName = $parts[-1]
$typeName = ($parts[0..($parts.Length-2)]) -join "."
$entryType = $modAsm.GetType($typeName)
$entryMethod = $entryType.GetMethod($methodName, [System.Reflection.BindingFlags]"Public,NonPublic,Static")
if (-not $entryMethod) { throw "EntryMethod not found: $($info.EntryMethod)" }
Write-Host "[OK] Info.json EntryMethod: $($info.EntryMethod)"

$settingsType = $modAsm.GetType("LastEvilOptimizer.Settings")
$settingsObj = [System.Activator]::CreateInstance($settingsType)
$ser = New-Object System.Xml.Serialization.XmlSerializer($settingsType)
$sw = New-Object System.IO.StringWriter
$ser.Serialize($sw, $settingsObj)
$sr = New-Object System.IO.StringReader($sw.ToString())
$rt = $ser.Deserialize($sr)
if (-not $rt.FixAutoGcEvery31Frames) { throw "Settings XML roundtrip failed" }
Write-Host "[OK] Settings XML serialization roundtrip"

$patchTypes = $modAsm.GetTypes() | Where-Object { $_.Namespace -eq "LastEvilOptimizer.Patches" -and -not $_.IsNested }
foreach ($pt in $patchTypes) {
    [System.Runtime.CompilerServices.RuntimeHelpers]::RunClassConstructor($pt.TypeHandle)
}
Write-Host "[OK] All $($patchTypes.Count) patch static constructors verified"

$hpAttrType = $harmonyAsm.GetType("HarmonyLib.HarmonyPatch")
$patchTools = $harmonyAsm.GetType("HarmonyLib.PatchClassProcessor")
$patchProcessor = $harmonyAsm.GetType("HarmonyLib.PatchProcessor")
$getOrigInst = $patchProcessor.GetMethod("GetOriginalInstructions", [Type[]]@([System.Reflection.MethodBase], [System.Reflection.Emit.ILGenerator]))
$nestedPatches = $modAsm.GetTypes() | Where-Object { $_.GetCustomAttributes($hpAttrType, $false).Length -gt 0 }

$prefixPostfixCount = 0
$transpilerCount = 0

foreach ($np in $nestedPatches) {
    $h = New-Object HarmonyLib.Harmony("Verify_" + $np.Name)
    $proc = $h.CreateClassProcessor($np)
    $hm = $patchTools.GetField("containerAttributes", [System.Reflection.BindingFlags]"NonPublic,Instance").GetValue($proc)
    $declType = $hm.declaringType
    $mName = $hm.methodName
    $mType = $hm.methodType
    $argTypes = $hm.argumentTypes

    $target = $null
    if ($mType -eq [HarmonyLib.MethodType]::Setter) {
        $prop = $declType.GetProperty($mName, [System.Reflection.BindingFlags]"Public,NonPublic,Instance,Static")
        if ($prop) { $target = $prop.GetSetMethod($true) }
    } elseif ($argTypes) {
        $target = $declType.GetMethod($mName, [System.Reflection.BindingFlags]"Public,NonPublic,Instance,Static", $null, $argTypes, $null)
    } else {
        $target = $declType.GetMethod($mName, [System.Reflection.BindingFlags]"Public,NonPublic,Instance,Static")
    }
    if (-not $target) { throw "Missing target for $($np.FullName): $declType::$mName" }

    $targetParams = @{}
    foreach ($tp in $target.GetParameters()) { $targetParams[$tp.Name] = $tp.ParameterType }

    foreach ($pm in $np.GetMethods([System.Reflection.BindingFlags]"Public,NonPublic,Static")) {
        if ($pm.Name -in @("Prefix", "Postfix")) {
            foreach ($pp in $pm.GetParameters()) {
                $pn = $pp.Name
                if ($pn -eq "__instance") {
                    if ($target.IsStatic) { throw "__instance on static method: $($np.FullName)" }
                } elseif ($pn -eq "__result" -or $pn -eq "__state") {
                } elseif (-not $targetParams.ContainsKey($pn)) {
                    throw "Unknown parameter $pn on $($np.FullName).$($pm.Name)"
                }
            }
            $prefixPostfixCount++
        } elseif ($pm.Name -eq "Transpiler") {
            $origIL = $getOrigInst.Invoke($null, @($target, $null))
            $outIL = @($pm.Invoke($null, @(,$origIL)))
            $matched = $false
            foreach ($ci in $outIL) {
                if ($ci.operand -is [System.Reflection.MethodInfo] -and $ci.operand.DeclaringType.Assembly -eq $modAsm) {
                    $matched = $true
                }
            }
            if (-not $matched) { throw "Transpiler replaced 0 instructions in $($target.DeclaringType.FullName).$($target.Name)" }
            $transpilerCount++
        }
    }
}

Write-Host "[OK] Verified $prefixPostfixCount Prefix/Postfix patches and $transpilerCount IL Transpilers across $($nestedPatches.Count) Harmony patch classes!"

} finally {
    [System.AppDomain]::CurrentDomain.remove_AssemblyResolve($resolveHandler)
}
