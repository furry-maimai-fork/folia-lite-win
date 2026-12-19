param(
    [string]$Title = '选择文件',
    [string]$Filter = '所有文件|*.*',
    [switch]$Multi
)

Add-Type -AssemblyName System.Windows.Forms

$dialog = New-Object System.Windows.Forms.OpenFileDialog
$dialog.Title = $Title
$dialog.Filter = $Filter
$dialog.Multiselect = [bool]$Multi
$dialog.RestoreDirectory = $true

if ($dialog.ShowDialog() -eq [System.Windows.Forms.DialogResult]::OK) {
    $result = [ordered]@{ files = @($dialog.FileNames) }
    Write-Output ($result | ConvertTo-Json -Compress)
} else {
    Write-Output '{"files":[]}'
}
