$ErrorActionPreference = 'Stop'
$path = Join-Path $PSScriptRoot 'SRFAddin.cs'
if (-not (Test-Path -LiteralPath $path)) {
    throw "SRFAddin.cs was not found in: $PSScriptRoot"
}

$code = [System.IO.File]::ReadAllText($path)
$backup = Join-Path $PSScriptRoot 'SRFAddin_before_fix.cs'
[System.IO.File]::Copy($path, $backup, $true)

# ActivateDoc3 requires the fourth argument to be passed by reference.
$code = $code.Replace('out activationErrors', 'ref activationErrors')
$code = $code.Replace('out restoreErrors', 'ref restoreErrors')

# Remove the leftover body of the old ExportFlatPatternDXF method.
$pattern = '(?s)\r?\n[ \t]{12}error = "";\s*if \(part == null\).*?(?=\r?\n[ \t]{8}private void ExportSelectedGroups\()'
$updated = [System.Text.RegularExpressions.Regex]::Replace($code, $pattern, "`r`n", 1)
if ($updated -eq $code) {
    throw 'The duplicate old method body was not found. The source file was not changed.'
}
$code = $updated

if ($code.Contains('out activationErrors') -or $code.Contains('out restoreErrors')) {
    throw 'The ref argument correction did not complete. The backup is preserved.'
}
if (($code -split 'private bool ExportFlatPatternDXF').Length -ne 2) {
    throw 'Unexpected number of ExportFlatPatternDXF declarations. The backup is preserved.'
}

[System.IO.File]::WriteAllText($path, $code, (New-Object System.Text.UTF8Encoding($false)))
Write-Host 'SUCCESS: SRFAddin.cs has been corrected.' -ForegroundColor Green
Write-Host "Corrected file: $path"
Write-Host "Backup file: $backup"
