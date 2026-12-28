# Tests .github/workflows/deploy.yml against the files it depends on, without running it: every setting of the Bicep
# templates is passed or left out on purpose, every value it reads is one core.bicep returns, and docs/deploy-github.md
# lists the variables it uses, none of which may come from outside the environment. A deployment sets every value, so a
# template setting missing here would silently go back to its default. Exits 1 on any failure.
$ErrorActionPreference = 'Stop'
$root = Join-Path $PSScriptRoot '../..'
$workflow = Get-Content (Join-Path $root '.github/workflows/deploy.yml') -Raw
$guide = Get-Content (Join-Path $root 'docs/deploy-github.md') -Raw

$failures = 0
function Check([string] $what, [string[]] $wrong) {
    if ($wrong) { Write-Host "FAIL ${what}: $($wrong -join ', ')"; $script:failures++ } else { Write-Host "ok   $what" }
}
function Find([string] $text, [string] $pattern) {
    [regex]::Matches($text, $pattern) | ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique
}

# The template settings that stay at their defaults, here and in the pipeline.
$leftOut = @{
    core = 'location', 'logRetentionDays', 'logDailyCapGb', 'apiKeySecretName', 'tags'
    app  = 'location', 'maxReplicas', 'tags'
}
foreach ($name in 'core', 'app') {
    $step = [regex]::Match($workflow, "(?s)- name: Deploy the $name.*?--template-file infra/$name\.bicep").Value
    $passed = @(Find $step '(?m)^\s+add (\w+) ')
    $template = @(Find (Get-Content (Join-Path $root "infra/$name.bicep") -Raw) '(?m)^param (\w+) ')
    if (-not $passed -or -not $template) { throw "Found no settings for $name.bicep; has the workflow's layout changed?" }
    Check "$name.bicep knows every setting passed" ($passed | Where-Object { $_ -cnotin $template })
    Check "$name.bicep has no setting that is neither passed nor left out on purpose" (
        $template | Where-Object { $_ -cnotin $passed -and $_ -cnotin $leftOut[$name] })
}

$outputs = Find (Get-Content (Join-Path $root 'infra/core.bicep') -Raw) '(?m)^output (\w+) '
Check 'core.bicep returns every value read from it' (Find $workflow '\$\(core (\w+)\)' | Where-Object { $_ -cnotin $outputs })
$outputs = Find (Get-Content (Join-Path $root 'infra/app.bicep') -Raw) '(?m)^output (\w+) '
Check 'app.bicep returns every value read from it' (
    Find $workflow '\.(\w+)\.value "\$RUNNER_TEMP/app\.json"' | Where-Object { $_ -cnotin $outputs })

$used = Find $workflow 'vars\.(\w+)'
$listed = Find $guide '(?m)^\| `([A-Z_]+)` \|'
Check 'the guide lists every variable the workflow uses' ($used | Where-Object { $_ -cnotin $listed })
Check 'the workflow uses every variable the guide lists' ($listed | Where-Object { $_ -cnotin $used })

# GitHub fills in a setting that the environment lacks from the repository or the organization, unless the first job refuses it.
$check, $deploy = $workflow -split '(?m)^  deploy:\r?$'
if (-not $deploy) { throw 'Found no deploy job; has the workflow''s layout changed?' }
$read = @(Find $deploy '\b((?:vars|secrets)\.\w+)')
$refused = @([regex]::Matches($check, "\$\{\{ ((?:vars|secrets)\.(\w+)) && '(\w+)' \}\}") |
    Where-Object { $_.Groups[2].Value -ceq $_.Groups[3].Value } | ForEach-Object { $_.Groups[1].Value })
if (-not $read) { throw 'Found no settings in the deploy job; has the workflow''s layout changed?' }
Check 'every setting of the deploy job is refused outside the environment' ($read | Where-Object { $_ -cnotin $refused })

# A variable or an input pasted into a script would be run as part of it. A script is its run: line and the lines under it.
$inside = -1
$scriptLines = foreach ($line in $workflow -split '\r?\n') {
    if ($line -match '^( *)(- )?run: ') { $inside = $Matches[1].Length + "$($Matches[2])".Length; $line; continue }
    if ($line.Trim() -and $line.Length - $line.TrimStart().Length -le $inside) { $inside = -1 }
    if ($inside -ge 0) { $line }
}
if (@($scriptLines).Count -lt 50) { throw 'Found hardly any script in deploy.yml; has its layout changed?' }
Check 'no script has an expression pasted into it' ($scriptLines | Where-Object { $_ -match '\$\{\{' } | ForEach-Object { $_.Trim() })

if ($failures) { Write-Host "$failures failed"; exit 1 }
Write-Host 'all passed'
