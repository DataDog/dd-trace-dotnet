param (
    [string]$Image,
    # Zero leaves Docker's memory limit unspecified.
    [ValidateScript({ $_ -ge 0 })]
    [long]$MemoryLimitBytes = 0,
    [string]$ContainerName,
    [string[]]$Environment = @(),
    [Parameter(Mandatory=$true)]
    [ValidateNotNullOrEmpty()]
    [string[]]$Command
)

$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($Image)) {
    $Image = & "$PSScriptRoot/get-windows-build-image.ps1"
}

# Callers supply signing/test credentials explicitly; never inherit the full environment.
$dockerArguments = @(
    'run', '--rm',
    '-v', "$(Get-Location):c:\mnt",
    '-e', 'CI_JOB_ID',
    '-e', 'CI_PROJECT_NAME',
    '-e', 'CI_JOB_NAME_SLUG',
    '-e', 'CI_PROJECT_URL',
    '-e', 'CI_PROJECT_DIR=c:\mnt',
    '-e', 'CI_PROJECT_PATH',
    '-e', 'CI_PIPELINE_ID',
    '-e', 'CI_PIPELINE_IID',
    '-e', 'CI_PIPELINE_URL',
    '-e', 'CI_JOB_URL',
    '-e', 'CI_JOB_NAME',
    '-e', 'CI_JOB_STAGE',
    '-e', 'CI_COMMIT_SHA',
    '-e', 'CI_COMMIT_BRANCH',
    '-e', 'CI_COMMIT_TAG',
    '-e', 'CI_COMMIT_REF_NAME',
    '-e', 'CI_COMMIT_MESSAGE',
    '-e', 'CI_COMMIT_AUTHOR',
    '-e', 'CI_COMMIT_TIMESTAMP',
    '-e', 'CI_RUNNER_ID',
    '-e', 'CI_RUNNER_TAGS',
    '-e', 'CI_MERGE_REQUEST_SOURCE_BRANCH_SHA',
    '-e', 'CI_MERGE_REQUEST_SOURCE_BRANCH_NAME',
    '-e', 'CI_MERGE_REQUEST_TARGET_BRANCH_SHA',
    '-e', 'CI_MERGE_REQUEST_DIFF_BASE_SHA',
    '-e', 'CI_MERGE_REQUEST_TARGET_BRANCH_NAME',
    '-e', 'CI_MERGE_REQUEST_IID',
    '-e', 'WINDOWS_BUILDER=true',
    '-e', 'AWS_NETWORKING=true',
    '-e', 'NUGET_CERT_REVOCATION_MODE=offline',
    # The test logger ignores .github/CODEOWNERS for GitLab repository URLs, so report against GitHub.
    # The DD_LOGGER_ prefix applies the override to the logger only, not to the tests themselves.
    '-e', 'DD_LOGGER_DD_GIT_REPOSITORY_URL=https://github.com/DataDog/dd-trace-dotnet.git'
)
if ($MemoryLimitBytes -gt 0) {
    $dockerArguments += @('-m', $MemoryLimitBytes.ToString([Globalization.CultureInfo]::InvariantCulture))
}
if (-not [string]::IsNullOrWhiteSpace($ContainerName)) {
    $dockerArguments += @('--name', $ContainerName)
}
foreach ($variable in $Environment) {
    if ($variable -notmatch '^[A-Za-z_][A-Za-z0-9_]*(=|$)') {
        throw 'Invalid container environment entry: expected NAME or NAME=VALUE'
    }
    $dockerArguments += @('-e', $variable)
}
$dockerArguments += $Image
$dockerArguments += $Command
& docker @dockerArguments
exit $LASTEXITCODE
