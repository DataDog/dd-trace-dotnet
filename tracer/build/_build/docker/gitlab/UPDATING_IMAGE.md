# Updating the GitLab CI Windows Docker Image

The Windows GitLab CI build container is defined by `gitlab.windows.dockerfile` and the install scripts in this directory. Windows build, signing, and shadow jobs use a content-addressed tag derived from the hash of every file in this directory.

## Preferred: build via GitLab CI

This is a single-PR flow. You do not need a local Windows machine with Docker Desktop, and you do not need to touch `DataDog/images`.

Publication is manual because the job builds branch-controlled Dockerfiles and scripts, then writes shared registry tags used by other pipelines. Keeping this step manual provides a review checkpoint before publication instead of publishing automatically from every PR. Pipelines that can reuse an existing image need no manual action.

### 1. Edit the image

Edit `gitlab.windows.dockerfile`, any of the `install_*.ps1` scripts, `entrypoint.bat`, etc. Every file in this directory contributes to the image hash, so any change produces a new tag.

### 2. Open a PR

Push the branch. `check-windows-ci-image` starts immediately in the `build` stage, without building or pushing images. Windows consumers depend on it explicitly, so unrelated build jobs do not wait for a global `.pre` check. If the image exists, consumers proceed without manual approval. Both image jobs are excluded when all consumers are excluded: tag pipelines, or pipelines with both `DEPLOY_TO_REL_ENV=true` and a nonempty `DOTNET_PACKAGE_VERSION`.

### 3. Publish a missing image manually

If the check fails because the image is missing, open the same pipeline in GitLab, review the image changes, and click **Run/play** on `build-windows-ci-image`. Wait for that job to succeed before retrying the check. This job is optional so pipelines with an existing image do not wait for approval. It will:

1. Compute the hash via `compute-image-hash.ps1`.
2. Short-circuit if the tag already exists in `registry.ddbuild.io/ci/dd-trace-dotnet/dd-trace-dotnet-docker-build`.
3. Otherwise pull `:latest` to warm the Docker layer cache, build the image, and push both the content-addressed tag and `:latest`.

A cold-cache build (e.g., rebasing the base image) has a 2-hour job timeout. A warm-cache build with only late-stage install changes should be much faster. Publication jobs are serialized by the `windows-ci-image` resource group.

### 4. Check the consumers

After publication succeeds, retry `check-windows-ci-image`, then retry any skipped or failed consumers. Retrying the check never builds or publishes an image.

If publication fails, inspect its logs, resolve the cause, and retry the manual job. For authentication or network failures in the check, fix those before retrying; they do not necessarily mean the image is missing. If a consumer reports a missing image, compare its expected tag with the publication job's tag and check that the push succeeded.

### Notes

- Manual publication restores a human checkpoint, not a registry permission boundary. Restricting untrusted jobs from overwriting shared tags remains a registry/CI Identity follow-up.
- The `:latest` tag is **only** used to seed the Docker build cache on the next rebuild. Nothing in the pipeline consumes `:latest` as an input at runtime; the consumer always pins to the content hash.
- Changes to `compute-image-hash.ps1` or this guide also invalidate the hash, because the script hashes every file in its own directory.

### vcpkg toolchain

`install_vcpkg.ps1` installs vcpkg into `C:\vcpkg` and pre-fetches the helper tools vcpkg would otherwise download on every build (e.g, `cmake`, `7zip` etc). 

- Keep `VCPKG_VERSION` in `gitlab.windows.dockerfile` in sync with the `vcpkgVersion` constant in `tracer/build/_build/Build.Steps.cs`, so the pre-fetched tool versions match what the build's vcpkg expects.

### Windows test runtimes and long paths

The image enables `LongPathsEnabled` and uses Microsoft's `dotnet-install.ps1`, pinned to the revision in the Dockerfile, to install additional x64 .NET and ASP.NET Core runtimes into the existing dotnet directory, preparing the shared image for later integration-test coverage as well as current unit tests. On Windows, the [ASP.NET Core runtime does not include the base .NET runtime](https://learn.microsoft.com/en-us/dotnet/core/install/windows), so both are installed explicitly. The .NET 11 SDK supplies its runtime; the base image supplies .NET Framework 4.8. The targeting packs selected in `install_vstudio.ps1` are separate build dependencies.

Keep the channel list in the Dockerfile aligned with the full Windows matrix in `GetTestingFrameworks` in `Build.Steps.cs`, not just the reduced PR matrix. Matching the Linux image policy, channel patches resolve during manual publication and remain fixed in the published image; ordinary jobs do not install runtimes. `-Runtime dotnet` and `-Runtime aspnetcore` install the shared frameworks without historical SDKs, `-SkipNonVersionedFiles` preserves the current host, and `-DownloadTimeout 120` bounds installer requests using its built-in retries. Each installer exit code is checked, then `dotnet --list-runtimes` is checked for both `Microsoft.NETCore.App` and `Microsoft.AspNetCore.App` in every requested channel and printed in the publication log.

Runtime URLs and payload SHA512 values are no longer maintained separately. Downloads use the Microsoft installer's HTTPS feed resolution; this is not an independently pinned payload-checksum guarantee. Republishing an image recipe can resolve newer patches within those channels, as it does on Linux. Update the installer revision deliberately and inspect the resulting inventory when publishing.

After publishing the new image, verify `LongPathsEnabled=1` inside a fresh container and run the full Windows managed-test matrix (including net48 and older .NET Core cells). Test jobs consume the prepared image without runtime downloads or registry edits. The runner-side Git long-path checkout hook is still required separately.

### Example PR

- [dd-trace-dotnet#7492](https://github.com/DataDog/dd-trace-dotnet/pull/7492) (earlier, local-build flow — for structural reference)

---

## Fallback: manual local build (legacy, retained for rollback)

This path is retained while the GitLab-native flow stabilises. Prefer the flow above. Remove this section once the new flow has been stable on master for ~2 weeks.

### Prerequisites

- Windows PC/Virtual Machine
- Docker Desktop with Windows containers enabled
- Push access to `datadog` DockerHub organization

### Steps

1. **Update the Dockerfile** — edit `gitlab.windows.dockerfile` with required changes (version environment variables, SHA256/SHA512 hashes, download URLs).

2. **Determine the tag.** Format: `dotnet<VERSION>-<STAGE>` (e.g., `dotnet10-rc2`). Major .NET version updates use the .NET version (e.g., `dotnet10-rc1`, `dotnet10-rc2`). Minor tooling updates append `.1`, `.2`, etc. (e.g., `dotnet10-rc2.1`).

3. **Build and push to DockerHub:**

   ```powershell
   $tag="<TAG>"
   echo "building datadog/dd-trace-dotnet-docker-build:$tag"
   cd tracer\build\_build\docker\gitlab
   docker build -f gitlab.windows.dockerfile --tag datadog/dd-trace-dotnet-docker-build:$tag .
   docker push datadog/dd-trace-dotnet-docker-build:$tag
   ```

4. **Test the image in GitLab CI.** Temporarily pin `.gitlab-ci.yml`'s `build:` job to `datadog/dd-trace-dotnet-docker-build:<TAG>` (overriding the computed content hash). Push and verify the CI build passes.

5. **Get the image digest:**

   ```powershell
   docker pull datadog/dd-trace-dotnet-docker-build:$tag
   docker inspect --format='{{index .RepoDigests 0}}' datadog/dd-trace-dotnet-docker-build:$tag
   ```

   Or use [crane](https://github.com/google/go-containerregistry/blob/main/cmd/crane/doc/crane.md):

   ```
   $ crane digest datadog/dd-trace-dotnet-docker-build:dotnet10-rc1
   sha256:180cb096b25d9c53e24b23d0324cd403cc7fe4e99c88ec2c20e851dc37d359ef
   ```

6. **Create mirror PR in `DataDog/images`.** Add entries to `mirror.yaml` and `mirror.lock.yaml`:

   **`mirror.yaml`:**
   ```yaml
   - source: "docker.io/datadog/dd-trace-dotnet-docker-build:<TAG>"
     dest:
       repo: "datadog/dd-trace-dotnet-docker-build"
       tag: "<TAG>"
     replication_target: "build"
     platforms:
       - "windows/amd64"
   ```

   **`mirror.lock.yaml`:**
   ```yaml
   - source: docker.io/datadog/dd-trace-dotnet-docker-build:<TAG>
     digest: sha256:<DIGEST_FROM_STEP_5>
   ```

   Merge. Mirror sync completes within a few minutes.

7. **Update `.gitlab-ci.yml`** to pin the `build:` job to `registry.ddbuild.io/images/mirror/datadog/dd-trace-dotnet-docker-build:<TAG>`, overriding the computed content hash. Merge.

### Example PRs (legacy flow)

- Image update: [dd-trace-dotnet#7492](https://github.com/DataDog/dd-trace-dotnet/pull/7492)
- Mirror: [images#7647](https://github.com/DataDog/images/pull/7647)
