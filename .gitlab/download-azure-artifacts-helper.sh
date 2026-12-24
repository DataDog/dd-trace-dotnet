#!/bin/bash
#
# Shared helpers for locating an Azure DevOps build for the current commit and downloading its
# published artifacts. Used by download-serverless-artifacts.sh, download-single-step-artifacts.sh
# and download-nuget-packages-to-sign.sh: each of those needs a different artifact (or set of
# artifacts) from the build and has its own fallback/post-download logic, but the "find the build,
# then poll it for an artifact" core is identical.
#
# This file is sourced by other scripts, not executed directly:
#   SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" &>/dev/null && pwd)"
#   source "$SCRIPT_DIR/download-azure-artifacts-helper.sh"
#
# Provides:
#   resolve_azure_build_id                                    - sets the global `AZDO_BUILD_ID`, or
#                                                                 exits 1 if no untried build for
#                                                                 the commit can be found, or exits
#                                                                 $AZDO_SUPERSEDED_EXIT_CODE if the
#                                                                 commit was batched away (see
#                                                                 "Batched CI builds" below)
#   download_azure_artifact <buildId> <artifactName> <dir>    - polls for and unzips one artifact
#                                                                 into <dir>/<artifactName>.
#                                                                 Returns 0 on success,
#                                                                 $AZDO_ARTIFACT_UNAVAILABLE if the
#                                                                 build finished without publishing
#                                                                 it, or 1 on a genuine timeout or
#                                                                 an unrecoverable download/unzip
#                                                                 failure (retried a few times first).
#                                                                 Never exits and never changes
#                                                                 `AZDO_BUILD_ID` itself.
#   download_azure_artifacts_from_one_build <dir> <name>...   - the caller-facing entry point:
#                                                                 downloads every named artifact
#                                                                 from a single build, discarding
#                                                                 and retrying against a different
#                                                                 build of the same commit if the
#                                                                 chosen one turns out unable to
#                                                                 publish one of them. Exits 1 if
#                                                                 no build can supply all of them.
#   flatten_azure_artifact <dir> <artifactName>               - moves <dir>/<artifactName>/* up into
#                                                                 <dir> and removes the now-empty
#                                                                 folder
#
# Batched CI builds: the Azure DevOps CI trigger (master, release/*, hotfix/*) uses `batch: true`
# (.azure-pipelines/ultimate-pipeline.yml). While a CI build of a branch runs, later pushes are
# coalesced into ONE build of the latest commit, queued only when the running build finishes; the
# intermediate commits never get a build of their own. So for a commit on one of those branches,
# resolve_azure_build_id may have to wait (up to $AZDO_BATCH_WAIT) for that build to be queued, and
# exits $AZDO_SUPERSEDED_EXIT_CODE if the commit was batched into a later commit's build - it never
# substitutes another commit's build. A build found that way may still be queued behind other work,
# so its artifact polls are budgeted from the build's own start (or queue) time:
# $AZDO_BATCHED_ARTIFACT_BUDGET instead of $ARTIFACT_TIMEOUT. The GitLab job timeouts in
# .gitlab-ci.yml are sized for AZDO_BATCH_WAIT + AZDO_BATCHED_QUEUE_ALLOWANCE + AZDO_BATCHED_ARTIFACT_BUDGET.

AZDO_API="https://dev.azure.com/datadoghq/dd-trace-dotnet/_apis/build"
AZDO_BUILD_DEFINITION=54
ARTIFACT_TIMEOUT=7200 # 2 hours per artifact poll, subject to GitLab's overall job timeout
ARTIFACT_POLL_INTERVAL=100
AZDO_BUILD_STATE_POLL_INTERVAL=300 # only re-check build status every 3rd artifact-poll tick
AZDO_ARTIFACT_UNAVAILABLE=2 # download_azure_artifact: build finished, artifact never published
AZDO_MAX_BUILD_ATTEMPTS=3
AZDO_DOWNLOAD_ATTEMPTS=3 # retries for the final curl+unzip step, unrelated to the polling timeout above
AZDO_TRIED_BUILDS="" # space-separated build ids resolve_azure_build_id should no longer offer
AZDO_CURL_RETRY_FLAGS="--retry 5 --retry-delay 2 --retry-connrefused" # transient errors only (5xx, 429, timeouts); a 404 is not retried. Use unquoted.
# Batched CI builds (see the header):
AZDO_SUPERSEDED_EXIT_CODE=3 # commit batched into a later commit's build; a hard failure in .gitlab-ci.yml
AZDO_BATCH_WAIT=12600 # 3.5h max wait for the batched build to be queued behind a running CI build
AZDO_BATCH_POLL_INTERVAL=300
AZDO_BATCHED_ARTIFACT_BUDGET=14400 # 4h per artifact, measured from the batched build's start time
AZDO_BATCHED_QUEUE_ALLOWANCE=1800 # job-timeout headroom for the batched build to leave the Azure queue
AZDO_BUDGET_FROM_BUILD_START=0 # set to 1 by resolve_azure_build_id when tier 4 picked the build
# Same hard-coded GitHub repository as the release download URLs in the download-*.sh scripts
# (migration touchpoint). Read-only, unauthenticated compare API, only used when local git can't answer.
AZDO_GITHUB_REPO="DataDog/dd-trace-dotnet"

# Curls $1 (an Azure DevOps builds-list URL) and echoes the response, or a `{"value":[]}`
# placeholder (with a warning to stderr) if the request still fails after retries - so a
# persistent error is treated as "no builds found" for this tier and falls through to the next
# one, instead of aborting the whole script via `set -o pipefail`.
_azure_curl_builds_or_empty() {
  local url="$1"
  local response
  if ! response=$(curl -fsS $AZDO_CURL_RETRY_FLAGS "$url"); then
    echo "  WARNING: failed to query Azure DevOps builds - treating as no results for this tier" >&2
    echo '{"value":[]}'
    return
  fi
  echo "$response"
}

# Echoes the first id on stdin that isn't in $AZDO_TRIED_BUILDS. Always returns 0, even when every
# candidate is excluded and nothing is echoed, so it never trips `set -o pipefail` as the LAST stage
# of the `AZDO_BUILD_ID=$(... | _azure_first_untried)` pipelines in resolve_azure_build_id. The
# curl/jq stages ahead of it in those pipelines are a separate concern - see
# _azure_curl_builds_or_empty above, which protects those.
_azure_first_untried() {
  local id
  while IFS= read -r id; do
    [ -z "$id" ] && continue
    case " $AZDO_TRIED_BUILDS " in
      *" $id "*) continue ;;
    esac
    echo "$id"
    return 0
  done
  return 0
}

# Returns 0 if the branch is covered by the (batched) Azure DevOps CI trigger, 1 otherwise. Keep in
# sync with `trigger: branches: include:` in .azure-pipelines/ultimate-pipeline.yml.
_azure_is_batched_ci_branch() {
  [ -z "$CI_COMMIT_TAG" ] || return 1
  case "$CI_COMMIT_BRANCH" in
    master|release/*|hotfix/*) return 0 ;;
    *) return 1 ;;
  esac
}

# Is commit $1 an ancestor of (or equal to) commit $2?
# Returns 0 (yes), 1 (no), or 2 (couldn't tell). Prefers the local git clone: the runner's shallow
# fetch may not contain commits pushed (or mirrored) after the job started, so a missing commit
# triggers one deepening fetch of the branch. A shallow history can only produce false "no"
# answers, never false "yes" ones. Only if git can't answer is GitHub's read-only, unauthenticated
# compare API used. Git answers are cached once definite (git is retried on every call otherwise,
# as a commit may simply not be mirrored yet); GitHub answers are cached whatever they are, so
# repeated polls don't eat into the shared unauthenticated rate limit.
AZDO_ANCESTRY_CACHE=" "
AZDO_GITHUB_ANCESTRY_CACHE=" "
_commit_is_ancestor() {
  local ancestor="$1" descendant="$2" key="$1:$2" rc status
  case "$AZDO_ANCESTRY_CACHE" in
    *" $key=0 "*) return 0 ;;
    *" $key=1 "*) return 1 ;;
  esac

  rc=0
  _commit_is_ancestor_git "$ancestor" "$descendant" </dev/null || rc=$?
  if [ "$rc" -eq 0 ] || [ "$rc" -eq 1 ]; then
    AZDO_ANCESTRY_CACHE="$AZDO_ANCESTRY_CACHE$key=$rc "
    return "$rc"
  fi

  case "$AZDO_GITHUB_ANCESTRY_CACHE" in
    *" $key=0 "*) return 0 ;;
    *" $key=1 "*) return 1 ;;
    *" $key=2 "*) return 2 ;;
  esac
  rc=2
  if status=$(curl -fsS $AZDO_CURL_RETRY_FLAGS "https://api.github.com/repos/${AZDO_GITHUB_REPO}/compare/${ancestor}...${descendant}" </dev/null | jq -r '.status // empty'); then
    case "$status" in
      ahead|identical) rc=0 ;;
      behind|diverged) rc=1 ;;
    esac
  fi
  AZDO_GITHUB_ANCESTRY_CACHE="$AZDO_GITHUB_ANCESTRY_CACHE$key=$rc "
  return "$rc"
}

_commit_is_ancestor_git() {
  local ancestor="$1" descendant="$2" rc
  command -v git >/dev/null 2>&1 && git rev-parse --git-dir >/dev/null 2>&1 || return 2
  if ! git cat-file -e "${descendant}^{commit}" 2>/dev/null || ! git cat-file -e "${ancestor}^{commit}" 2>/dev/null; then
    git fetch --quiet --no-tags --depth=200 origin "+refs/heads/${CI_COMMIT_BRANCH}:refs/remotes/origin/${CI_COMMIT_BRANCH}" >&2 || true
  fi
  git cat-file -e "${descendant}^{commit}" 2>/dev/null && git cat-file -e "${ancestor}^{commit}" 2>/dev/null || return 2
  rc=0
  git merge-base --is-ancestor "$ancestor" "$descendant" 2>/dev/null || rc=$?
  if [ "$rc" -eq 0 ] || [ "$rc" -eq 1 ]; then
    return "$rc"
  fi
  return 2
}

# Tier 4 of resolve_azure_build_id (see "Batched CI builds" in the header). Walks the branch's
# CI/manual/scheduled builds newest-first and:
#   - sets AZDO_BUILD_ID if a build of exactly $CI_COMMIT_SHA shows up;
#   - exits $AZDO_SUPERSEDED_EXIT_CODE if a build of a LATER commit of the branch exists (whatever its
#     status/result). Its artifacts are never used - they belong to another commit;
#   - otherwise polls for up to $AZDO_BATCH_WAIT while ANY build of the branch is queued/running, as
#     this commit may be waiting for the batched build that follows it.
# Returns without setting AZDO_BUILD_ID if none of the above applies.
_azure_wait_for_batched_build() {
  local branchName="refs/heads/$CI_COMMIT_BRANCH"
  local url="${AZDO_API}/builds?api-version=7.1&definitions=${AZDO_BUILD_DEFINITION}&\$top=20&queryOrder=queueTimeDescending&branchName=$branchName&reasonFilter=manual,individualCI,batchedCI,schedule"
  local elapsed=0 response builds id version status reason inFlight rc

  while true; do
    response=$(_azure_curl_builds_or_empty "$url")
    # In-flight is decided from the whole list, not just the part walked below: a manual or
    # scheduled build of an older commit can be queued after (and finish before) the running CI build.
    inFlight=$(jq -r '[.value[] | select(.status != "completed")] | length' <<<"$response")
    builds=$(jq -r '.value[] | "\(.id) \(.sourceVersion) \(.status) \(.reason)"' <<<"$response")

    while read -r id version status reason; do
      [ -z "$id" ] && continue
      if [ "$version" = "$CI_COMMIT_SHA" ]; then
        case " $AZDO_TRIED_BUILDS " in
          *" $id "*)
            echo "Build '$id' for commit '$CI_COMMIT_SHA' was already tried and rejected"
            return 0 ;;
        esac
        AZDO_BUILD_ID="$id"
        echo "Found build '$id' for commit '$CI_COMMIT_SHA' on branch '$branchName'"
        return 0
      fi

      rc=0
      _commit_is_ancestor "$CI_COMMIT_SHA" "$version" || rc=$?
      if [ "$rc" -eq 0 ]; then
        echo "SUPERSEDED: Azure DevOps batched commit '$CI_COMMIT_SHA' into build '$id' of later commit '$version' (branch '$branchName'), so no build of this exact commit exists or will be created."
        echo "Not using that build's artifacts, as they belong to a different commit. The pipeline for '$version' (or a later commit) carries the signal and publishes the artifacts."
        echo "If artifacts for exactly this commit are needed (e.g. to release it), queue a manual Azure DevOps run of the 'consolidated-pipeline' for this commit on '$branchName', then retry this job."
        echo "Build URL: https://dev.azure.com/datadoghq/dd-trace-dotnet/_build/results?buildId=$id"
        exit "$AZDO_SUPERSEDED_EXIT_CODE"
      fi

      # CI builds are queued in commit order, so once we reach a CI build of an ancestor of this
      # commit, no older CI build can include it. Manual/scheduled builds can target any commit at any
      # time, so they don't end the walk.
      case "$reason" in
        individualCI|batchedCI)
          rc=0
          _commit_is_ancestor "$version" "$CI_COMMIT_SHA" || rc=$?
          if [ "$rc" -eq 0 ]; then
            break
          fi
          ;;
      esac
    done <<<"$builds"

    if [ "$inFlight" -eq 0 ]; then
      echo "No build of branch '$branchName' is queued or running, so no batched build for commit '$CI_COMMIT_SHA' is pending"
      return 0
    fi
    if (( elapsed >= AZDO_BATCH_WAIT )); then
      echo "Gave up after ${AZDO_BATCH_WAIT}s waiting for a batched build of commit '$CI_COMMIT_SHA' to be queued on '$branchName'"
      return 0
    fi

    echo "  A build of '$branchName' is still in flight; waiting for Azure DevOps to queue the batched build that will include commit '$CI_COMMIT_SHA' (elapsed: ${elapsed}s / ${AZDO_BATCH_WAIT}s)"
    sleep "$AZDO_BATCH_POLL_INTERVAL"
    (( elapsed += AZDO_BATCH_POLL_INTERVAL ))
  done
}

# Resolves the Azure DevOps build id for $CI_COMMIT_SHA / $CI_COMMIT_BRANCH and sets the global
# `AZDO_BUILD_ID`, skipping any build already listed in $AZDO_TRIED_BUILDS. Exits 1 if no such build
# can be found, or $AZDO_SUPERSEDED_EXIT_CODE if the commit was batched into a later build.
#
# Prefer the build that was actually triggered for this exact (branch, commit). Azure DevOps
# builds can be parameterized (e.g. debug mode), so two builds of the same commit are not
# necessarily identical — so we match from most-specific to least-specific, and only broaden
# when the precise build can't be found:
#   1. the PR build for this branch + commit (most likely a "full" build)
#   2. a standalone (manual/individualCI/batchedCI) build for this branch + commit
#   3. as a last resort, ANY build carrying this commit on any branch. This rescues pipelines
#      that the GitLab mirror attributed to a ref that merely *contains* the commit (e.g. a
#      feature branch rebased onto this master commit), where no (branch, SHA) build exists.
#   4. for a CI-triggered branch (master, release/*, hotfix/*) only: wait for the batched build that
#      will include this commit, or detect that the commit was batched away (superseded) - see
#      _azure_wait_for_batched_build.
resolve_azure_build_id() {
  local branchName="refs/heads/$CI_COMMIT_BRANCH"

  echo "Looking for an azure devops build for commit '$CI_COMMIT_SHA' (branch '$branchName') to start"

  # 1. PR build for this branch + commit
  local allBuildsForPrUrl="${AZDO_API}/builds?api-version=7.1&definitions=${AZDO_BUILD_DEFINITION}&\$top=100&queryOrder=queueTimeDescending&reasonFilter=pullRequest"
  AZDO_BUILD_ID=$(_azure_curl_builds_or_empty "$allBuildsForPrUrl" | jq -r --arg version "$CI_COMMIT_SHA" --arg branch "$CI_COMMIT_BRANCH" '.value[] | select(.triggerInfo["pr.sourceBranch"] == $branch and .triggerInfo["pr.sourceSha"] == $version)  | .id' | _azure_first_untried)

  # 2. Standalone (manual/individualCI/batchedCI) build for this branch + commit
  if [ -z "${AZDO_BUILD_ID}" ]; then
    echo "No PR build found for commit '$CI_COMMIT_SHA' on branch '$branchName'. Checking for standalone builds..."
    local allBuildsForBranchUrl="${AZDO_API}/builds?api-version=7.1&definitions=${AZDO_BUILD_DEFINITION}&\$top=10&queryOrder=queueTimeDescending&branchName=$branchName&reasonFilter=manual,individualCI,batchedCI"
    AZDO_BUILD_ID=$(_azure_curl_builds_or_empty "$allBuildsForBranchUrl" | jq -r --arg version "$CI_COMMIT_SHA" '.value[] | select(.sourceVersion == $version and .reason != "schedule")  | .id' | _azure_first_untried)
  fi

  # 3. Last resort: any build carrying this commit, regardless of branch (prefer non-scheduled).
  # Unlike tiers 1-2 (which intentionally wait on an in-progress build for this exact branch),
  # tier 3's commit is already built elsewhere, so we prefer a completed-successful build to avoid
  # locking onto a queued/canceled/failed newer build and polling it until the artifact timeout; we
  # still fall back to an in-progress build if no successful one is found.
  if [ -z "${AZDO_BUILD_ID}" ]; then
    echo "No build found on branch '$branchName' for commit '$CI_COMMIT_SHA'. Falling back to any build carrying this commit..."
    local allBuildsUrl="${AZDO_API}/builds?api-version=7.1&definitions=${AZDO_BUILD_DEFINITION}&\$top=200&queryOrder=queueTimeDescending"
    AZDO_BUILD_ID=$(_azure_curl_builds_or_empty "$allBuildsUrl" | jq -r --arg version "$CI_COMMIT_SHA" '
      [ .value[] | select((.triggerInfo["pr.sourceSha"] == $version) or (.sourceVersion == $version)) ]
      | ( map(select(.reason != "schedule" and .result == "succeeded"))
        + map(select(.reason == "schedule"  and .result == "succeeded"))
        + map(select(.reason != "schedule"))
        + map(select(.reason == "schedule")) )
      | .[].id' | _azure_first_untried)
  fi

  # 4. CI-triggered branch: the batched build may not be queued yet, or this commit was batched away.
  AZDO_BUDGET_FROM_BUILD_START=0
  if [ -z "${AZDO_BUILD_ID}" ] && _azure_is_batched_ci_branch; then
    echo "No build found yet for commit '$CI_COMMIT_SHA'. CI builds of '$branchName' are batched: checking whether a batched build is pending or this commit was superseded..."
    _azure_wait_for_batched_build
    if [ -n "${AZDO_BUILD_ID}" ]; then
      AZDO_BUDGET_FROM_BUILD_START=1
    fi
  fi

  if [ -z "${AZDO_BUILD_ID}" ]; then
    if [ -n "$AZDO_TRIED_BUILDS" ]; then
      echo "No usable build found for commit '$CI_COMMIT_SHA' (branch '$branchName'): already tried and rejected build(s):$AZDO_TRIED_BUILDS"
    else
      echo "No build found for commit '$CI_COMMIT_SHA' (branch '$branchName') in the recent build history"
    fi
    exit 1
  fi

  echo "Found build with id '$AZDO_BUILD_ID' for commit '$CI_COMMIT_SHA'"
}

# Sets the globals AZDO_BUILD_STATUS / AZDO_BUILD_RESULT for the given build, and
# AZDO_BUILD_START_EPOCH to its start time (or its queue time while it hasn't started; empty if unknown).
azure_build_state() {
  local buildId="$1"
  local response
  if ! response=$(curl -fsS $AZDO_CURL_RETRY_FLAGS "${AZDO_API}/builds/${buildId}?api-version=7.1"); then
    echo "  WARNING: failed to query status for build $buildId" >&2
    AZDO_BUILD_STATUS="unknown"
    AZDO_BUILD_RESULT="unknown"
    AZDO_BUILD_START_EPOCH=""
    return
  fi
  AZDO_BUILD_STATUS=$(jq -r '.status // "unknown"' <<<"$response" 2>/dev/null || echo "unknown")
  AZDO_BUILD_RESULT=$(jq -r '.result // "none"' <<<"$response" 2>/dev/null || echo "none")
  AZDO_BUILD_START_EPOCH=$(jq -r '(.startTime // .queueTime // empty) | sub("\\.[0-9]+"; "") | fromdateiso8601' <<<"$response" 2>/dev/null || echo "")
}

# Fetches the artifacts-list response for $1, or echoes an empty string on failure. Azure returns
# a 404 while the named artifact isn't published yet: that's the ordinary polling case, so it's
# treated like any other failure (empty response => no downloadUrl => keep polling), and curl's
# own stderr message says which one it was.
_azure_fetch_artifacts_response() {
  local url="$1"
  local response
  if ! response=$(curl -fsS $AZDO_CURL_RETRY_FLAGS "$url"); then
    echo ""
    return
  fi
  echo "$response"
}

# Polls for the named artifact on the given build for up to $ARTIFACT_TIMEOUT seconds (batched builds
# found by tier 4: $AZDO_BATCHED_ARTIFACT_BUDGET from the build's start time), then
# downloads and unzips it into <targetDir>/<artifactName>.
#
# Returns:
#   0                          - downloaded successfully
#   $AZDO_ARTIFACT_UNAVAILABLE - the build has finished and will never publish this artifact
#                                (build `result` alone is NOT used for this: failed builds
#                                routinely still publish every artifact, so only
#                                "status == completed and the artifact still isn't there" counts)
#   1                          - genuine timeout (the build is still running when the poll budget runs out)
#                                or the download/unzip step failed after $AZDO_DOWNLOAD_ATTEMPTS retries
#
# Never calls `exit` and never reassigns `AZDO_BUILD_ID` - switching to a different build is entirely
# up to the caller (see download_azure_artifacts_from_one_build below).
download_azure_artifact() {
  local buildId="$1"
  local artifactName="$2"
  local targetDir="$3"

  echo ""
  echo "=== Downloading artifact '$artifactName' ==="

  local artifactsUrl="${AZDO_API}/builds/${buildId}/artifacts?api-version=7.1&artifactName=${artifactName}"
  local downloadUrl="" response="" elapsed=0
  # Poll deadline (epoch seconds). Normally $ARTIFACT_TIMEOUT from now; for a batched build found by
  # tier 4, $AZDO_BATCHED_ARTIFACT_BUDGET from the build's start time (re-read on every status check,
  # as the build may still be queued when polling starts).
  local deadline=$(( $(date +%s) + ARTIFACT_TIMEOUT )) budgetLabel="${ARTIFACT_TIMEOUT}s"
  AZDO_BUILD_STATUS="unknown"
  AZDO_BUILD_RESULT="unknown"
  AZDO_BUILD_START_EPOCH=""

  while true; do
    echo "Checking for artifacts at: ${artifactsUrl}"
    # If the artifact doesn't exist, .resource.downloadUrl will be null, so we filter that out
    response=$(_azure_fetch_artifacts_response "${artifactsUrl}")
    downloadUrl=$(echo "$response" | jq -r '.resource.downloadUrl | select( . != null )')

    if [ -n "${downloadUrl}" ]; then
      break
    fi

    # Checking build status is a second API call, so only do it every 3rd tick (~5 minutes) instead
    # of every tick - except the very first, so an already-completed build is caught immediately.
    if (( elapsed % AZDO_BUILD_STATE_POLL_INTERVAL == 0 )); then
      azure_build_state "$buildId"
      if [ "$AZDO_BUDGET_FROM_BUILD_START" = "1" ] && [ -n "$AZDO_BUILD_START_EPOCH" ]; then
        deadline=$(( AZDO_BUILD_START_EPOCH + AZDO_BATCHED_ARTIFACT_BUDGET ))
        budgetLabel="${AZDO_BATCHED_ARTIFACT_BUDGET}s from the build's start (or queue) time"
      fi
    fi
    if [ "$AZDO_BUILD_STATUS" = "completed" ]; then
      # The status read above and the artifact publish can race - re-check once before giving up.
      response=$(_azure_fetch_artifacts_response "${artifactsUrl}")
      downloadUrl=$(echo "$response" | jq -r '.resource.downloadUrl | select( . != null )')
      if [ -n "${downloadUrl}" ]; then
        break
      fi

      echo "  Build $buildId finished as '$AZDO_BUILD_RESULT' without publishing '$artifactName'"
      return "$AZDO_ARTIFACT_UNAVAILABLE"
    fi

    if (( $(date +%s) >= deadline )); then
      echo "ERROR: No downloadUrl found within ${budgetLabel} (polled ${elapsed}s) for artifact '$artifactName' (commit '$CI_COMMIT_SHA' on branch 'refs/heads/$CI_COMMIT_BRANCH'). Last known build status: '$AZDO_BUILD_STATUS'; result: '$AZDO_BUILD_RESULT'."
      if [ "$AZDO_BUILD_STATUS" = "inProgress" ]; then
        echo "ERROR: Build $buildId was still running when artifact polling timed out."
      fi
      echo "Last API response:"
      echo "$response" | jq '.'
      echo ""
      echo "Build URL: https://dev.azure.com/datadoghq/dd-trace-dotnet/_build/results?buildId=$buildId"
      return 1
    fi

    echo "  Waiting for '$artifactName' - build $buildId is $AZDO_BUILD_STATUS (elapsed: ${elapsed}s, budget: ${budgetLabel})"
    sleep "$ARTIFACT_POLL_INTERVAL"
    (( elapsed += ARTIFACT_POLL_INTERVAL ))
  done

  echo "Downloading artifact '$artifactName' from ${downloadUrl}"
  # download_azure_artifact runs with `set -e` suppressed (it's invoked as `if download_azure_artifact
  # ...; then` by its caller), so every command below must check its own exit status explicitly.
  # A curl/unzip failure here is a one-off transient error (network blip, truncated write), not a
  # build problem, so retry a few times before giving up - unlike the poll loop above, this is not
  # a "genuine timeout" and doesn't warrant discarding the build and starting over.
  local downloadAttempt
  for (( downloadAttempt = 1; downloadAttempt <= AZDO_DOWNLOAD_ATTEMPTS; downloadAttempt++ )); do
    if curl -fsS $AZDO_CURL_RETRY_FLAGS -o "$targetDir/artifact.zip" "$downloadUrl" && unzip -o "$targetDir/artifact.zip" -d "$targetDir"; then
      rm -f "$targetDir/artifact.zip"
      return 0
    fi
    echo "  WARNING: failed to download/unzip '$artifactName' (attempt $downloadAttempt/$AZDO_DOWNLOAD_ATTEMPTS)" >&2
    rm -f "$targetDir/artifact.zip"
    (( downloadAttempt < AZDO_DOWNLOAD_ATTEMPTS )) && sleep 5
  done

  echo "ERROR: failed to download/unzip artifact '$artifactName' after $AZDO_DOWNLOAD_ATTEMPTS attempts" >&2
  return 1
}

# Downloads every named artifact from a SINGLE Azure DevOps build into <targetDir>/<artifactName>
# each. If that build turns out never to publish one of them, discards everything downloaded for
# this attempt and starts over against a different build of the same commit (bounded by
# $AZDO_MAX_BUILD_ATTEMPTS) - artifacts from two different builds are never mixed together. On
# return, the global `AZDO_BUILD_ID` holds the build every artifact actually came from.
#
# resolve_azure_build_id exits 1 as soon as it has no untried build left to offer, so "there's no
# better build available" fails fast instead of waiting out a doomed poll.
# A polling timeout exits immediately without trying another build. Only a completed build
# missing an artifact triggers build reselection. Each artifact poll starts a fresh local timer,
# but GitLab's overall job timeout still caps the total time across all artifacts and attempts.
download_azure_artifacts_from_one_build() {
  local targetDir="$1"
  shift
  local artifactNames=("$@")

  local attempt
  for (( attempt = 1; attempt <= AZDO_MAX_BUILD_ATTEMPTS; attempt++ )); do
    AZDO_BUILD_ID=""
    resolve_azure_build_id

    local artifactName ok=1 rc
    for artifactName in "${artifactNames[@]}"; do
      if download_azure_artifact "$AZDO_BUILD_ID" "$artifactName" "$targetDir"; then
        rc=0
      else
        rc=$?
      fi

      if [ "$rc" -eq 0 ]; then
        continue
      fi

      if [ "$rc" -eq "$AZDO_ARTIFACT_UNAVAILABLE" ]; then
        ok=0
        break
      fi

      # Genuine timeout, or a download/unzip failure that survived retries - not recoverable by
      # trying a different build.
      exit 1
    done

    if [ "$ok" -eq 1 ]; then
      return 0
    fi

    echo "Discarding partial downloads from build $AZDO_BUILD_ID and trying a different build (attempt $attempt/$AZDO_MAX_BUILD_ATTEMPTS)"
    AZDO_TRIED_BUILDS="$AZDO_TRIED_BUILDS $AZDO_BUILD_ID"
    find "${targetDir:?}" -mindepth 1 -delete
  done

  echo "ERROR: exhausted $AZDO_MAX_BUILD_ATTEMPTS build attempt(s) for commit '$CI_COMMIT_SHA' without obtaining: ${artifactNames[*]}"
  exit 1
}

# Moves the contents of <targetDir>/<artifactName>/ up into <targetDir> and removes the now-empty
# <artifactName> folder.
flatten_azure_artifact() {
  local targetDir="$1"
  local artifactName="$2"

  mv "$targetDir/$artifactName"/* "$targetDir"
  rmdir "$targetDir/$artifactName"
}
