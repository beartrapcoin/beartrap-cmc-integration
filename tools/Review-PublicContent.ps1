param([string] $Root = (Split-Path -Parent $PSScriptRoot))

$ErrorActionPreference = 'Stop'
$rootPath = (Resolve-Path -LiteralPath $Root).Path.TrimEnd('\')
$prefix = $rootPath + '\'
$issues = New-Object 'System.Collections.Generic.List[string]'
$files = @(Get-ChildItem -LiteralPath $rootPath -Recurse -File -Force)
$allowedExtensions = @('.cs', '.csproj', '.sln', '.md', '.json', '.ps1')
$syntheticMarkers = @(
    'test-key', 'test-only-key', 'another-test-key', 'rotated-test-key',
    'synthetic-only', '0:SYNTHETIC_OFFLINE_ONLY'
)
$rules = [ordered]@{
    'pem-material' = '-----BEGIN (?:[A-Z]+ )?PRIVATE KEY-----'
    'github-token' = '\b(?:gh[pousr]_[A-Za-z0-9]{30,}|github_pat_[A-Za-z0-9_]{40,})\b'
    'aws-access-key' = '\b(?:AKIA|ASIA)[A-Z0-9]{16}\b'
    'telegram-token' = '\b[1-9][0-9]{5,}:[A-Za-z0-9_-]{30,}\b'
    'jwt' = '\beyJ[A-Za-z0-9_-]{15,}\.[A-Za-z0-9_-]{15,}\.[A-Za-z0-9_-]{15,}\b'
    'private-user-path' = '(?i)[a-z]:[\\/]+Users[\\/]'
}
$credentialAssignment = '(?im)\b(?:api[_-]?key|bot[_-]?token|password|client[_-]?secret|private[_-]?key)["''\]]*\s*[:=]\s*["'']([^"'']+)["'']'
$privateReference = 'BearTrap\.Hackathon|beartrap-wallet-risk-analyzer|CmcHolderCountClient'
$privateImplementation = '\b(?:class|record|interface)\s+(?:ArtificialVolume\w*|HiddenSupply\w*|HiddenDeveloper\w*|FreshWalletCluster\w*|RiskScor\w*|ContractSecurity\w*|WalletAuth\w*|HolderVerification\w*)'

foreach ($directory in Get-ChildItem -LiteralPath $rootPath -Recurse -Directory -Force) {
    if ($directory.Name -in @('.git', 'bin', 'obj', 'node_modules', 'App_Data', 'fixtures', 'TestResults')) {
        $relative = $directory.FullName.Substring($prefix.Length)
        $issues.Add("$relative : forbidden-directory")
    }
}

foreach ($file in $files) {
    $relative = $file.FullName.Substring($prefix.Length)
    if ($file.Extension -notin $allowedExtensions -and $file.Name -ne '.gitignore') {
        $issues.Add("$relative : unexpected-file-type")
        continue
    }
    if ($file.Extension -eq '.json' -and $relative -ne 'appsettings.example.json') {
        $issues.Add("$relative : unexpected-json-or-fixture")
    }
    $text = [IO.File]::ReadAllText($file.FullName)
    foreach ($rule in $rules.GetEnumerator()) {
        if ([regex]::IsMatch($text, $rule.Value)) { $issues.Add("$relative : $($rule.Key)") }
    }
    foreach ($match in [regex]::Matches($text, $credentialAssignment)) {
        $value = $match.Groups[1].Value
        if ($relative.StartsWith('tests\') -and $syntheticMarkers -ccontains $value) { continue }
        $issues.Add("$relative : credential-literal")
    }
    if ($file.Extension -in @('.cs', '.csproj', '.sln')) {
        if ([regex]::IsMatch($text, $privateReference)) { $issues.Add("$relative : private-reference") }
        if ([regex]::IsMatch($text, $privateImplementation)) { $issues.Add("$relative : private-implementation") }
    }
    if ($file.Extension -eq '.csproj') {
        [xml] $project = $text
        foreach ($reference in $project.SelectNodes('//ProjectReference')) {
            $target = [IO.Path]::GetFullPath((Join-Path $file.DirectoryName $reference.Include))
            if (-not $target.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase) -or
                -not (Test-Path -LiteralPath $target -PathType Leaf)) {
                $issues.Add("$relative : external-or-missing-project-reference")
            }
        }
    }
}

if ($issues.Count -gt 0) {
    $issues | Sort-Object -Unique | ForEach-Object { Write-Output $_ }
    throw "Public-content review failed. Potential values were not printed."
}
Write-Output "PASS: $($files.Count) files checked; no matched credential, private-code, runtime-data or project-boundary violations."
Write-Output 'Pattern-based local review only; not a security certification or license clearance.'
