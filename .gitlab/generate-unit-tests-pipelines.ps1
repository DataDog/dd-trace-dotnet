param ([switch]$IncludeIntegrationTests)

$ErrorActionPreference = 'Stop'

$containerEnvironment = @(
    'CI=true',
    'GITLAB_CI',
    'CI_PIPELINE_SOURCE',
    'force_run_tests_with_isAsmChanged',
    'force_run_tests_with_isTracerChanged',
    'force_run_tests_with_isDebuggerChanged',
    'force_run_tests_with_isProfilerChanged',
    'force_run_tests_with_isCiVisibilityChanged'
)
if ($env:CI_MERGE_REQUEST_TARGET_BRANCH_NAME) {
    $containerEnvironment += "TargetBranch=$($env:CI_MERGE_REQUEST_TARGET_BRANCH_NAME)"
}

# NUKE owns the version-to-release-branch mapping; Git stays on the runner because
# its checkout may use alternates that are inaccessible inside the container.
& "$PSScriptRoot/run-windows-container.ps1" -MemoryLimitBytes 20GB -Environment $containerEnvironment -Command @('WriteGitlabUnitTestsBaseBranch')
if ($LASTEXITCODE -ne 0) { throw "Comparison branch resolution failed ($LASTEXITCODE)" }

$baseBranch = (Get-Content .gitlab/generated/base-branch.txt -Raw).Trim()
if (-not $baseBranch.StartsWith('origin/')) { throw 'Expected an origin comparison branch from NUKE' }

$targetBranch = $baseBranch.Substring('origin/'.Length)
git check-ref-format "refs/heads/${targetBranch}"
if ($LASTEXITCODE -ne 0) { throw 'Invalid comparison branch from NUKE' }

git fetch --no-tags origin "+refs/heads/${targetBranch}:refs/remotes/origin/${targetBranch}"
if ($LASTEXITCODE -ne 0) { throw 'Failed to fetch the comparison branch' }

$changedFiles = @(git diff --name-only "${baseBranch}...HEAD")
if ($LASTEXITCODE -ne 0) { throw 'Failed to determine changed files' }

$changedFilesPath = Join-Path (Get-Location) '.gitlab/generated/changed-files.json'
[IO.File]::WriteAllText($changedFilesPath, (ConvertTo-Json -InputObject $changedFiles), (New-Object Text.UTF8Encoding $false))
$includeAll = $env:SHADOW_ALL_TEST_FRAMEWORKS -eq 'true' -or $env:run_all_test_frameworks -eq 'true'
$targets = @('GenerateGitlabUnitTestsPipelines')
if ($IncludeIntegrationTests) {
    $targets += 'GenerateGitlabIntegrationTestsPipelines'
}

& "$PSScriptRoot/run-windows-container.ps1" -MemoryLimitBytes 20GB -Environment $containerEnvironment -Command (
    $targets + @('--GitlabChangedFiles', 'c:\mnt\.gitlab\generated\changed-files.json') +
    @('--IncludeAllTestFrameworks', $includeAll.ToString())
)
if ($LASTEXITCODE -ne 0) { throw "Test matrix generation failed ($LASTEXITCODE)" }
