# Updating the Linux build/unit-test images

Linux shadow jobs pull prepared images, refresh NUKE in a local image derived from that exact environment, and never publish images. The root pipeline exposes two optional, manual publication matrices:

- `build-linux-ci-images-x64`, on `docker-in-docker:amd64`: Ubuntu, Alpine and universal.
- `build-linux-ci-images-arm64`, on `docker-in-docker:arm64`: Ubuntu, Alpine and universal.

Each toolchain family runs in its own job, preserving builder/tester layer reuse within that family without accumulating all toolchains in one Docker daemon. For example, `build-linux-ci-images-x64: [ubuntu]` publishes only the x64 Ubuntu builder/tester environments. Publication is serialized per architecture/family across pipelines. Jobs report Docker storage usage before publication and on failure; they never prune the daemon.

Publication runs candidate-controlled Dockerfiles and writes shared registry tags, so review the inputs before starting either job. This is a human checkpoint, not a registry permission boundary. Normal pipelines with existing images need no approval. No `latest` tag is published or consumed.

## Inventory and inputs

| Environment | Architectures | SDK |
| --- | --- | --- |
| Ubuntu builder/tester (glibc 2.17 sysroot) | x64, ARM64 | `LINUX_DOTNET_SDK_VERSION` in `linux-build-common.yml` |
| Alpine builder/tester | x64, ARM64 | `LINUX_DOTNET_SDK_VERSION` in `linux-build-common.yml` |
| Universal native builder | x64, ARM64 | `LINUX_DOTNET_SDK_VERSION` in `linux-build-common.yml` |

[`linux-ci-images.sh`](../../../.gitlab/linux-ci-images.sh) owns the image references and publication flow. Tags in `registry.ddbuild.io/ci/dd-trace-dotnet/dd-trace-dotnet-linux-ci` contain a recipe hash, environment, role and architecture. The hash includes the toolchain Dockerfiles, SDK version, image-layer definitions and publication helpers. It excludes NUKE source and restore inputs, which the consumer's local Docker build refreshes, and this guide. Existing tags are skipped rather than overwritten.

Publication builds the shared Dockerfiles' `builder` stages directly. Ubuntu/Alpine testers use `gitlab-tester`, which extends the existing `tester` with the pinned Datadog CA layer. Azure/local `builder` and `tester` targets do not require that private-registry image; the devcontainer, Compose services and local scripts explicitly select `tester`. Keep the CA digest aligned in both Dockerfiles. Runtime channels resolve during manual publication, not ordinary test jobs.

Consumers use [`linux-nuke.dockerfile`](../../../.gitlab/linux-nuke.dockerfile) with the selected published image as `BASE_IMAGE`, retaining its SDK, native toolchain, test runtimes and certificates. The refresh clears the baked `/build` tree before copying the checkout's NUKE sources, so deleted sources cannot linger. The context's `.dockerignore` excludes checkout `bin`/`obj`. Jobs execute `/build/bin/Debug/_build.dll` from the local-only `-local` image, without a separate startup bootstrap. Managed-test consumers still execute producer test DLLs without restoring or compiling product/test projects.

Docker can reuse local refresh layers when available; a cold runner rebuilds NUKE using the published image's NuGet package cache. Inline cache metadata is not required. Consumers never rebuild the environment Dockerfiles, even on a cache miss, so moving upstream base tags cannot change their toolchain. Helper changes still produce new published-image hashes; publish those tags before retrying consumers.

## Update and validate

1. Edit the environment inputs or SDK pins. Keep `LINUX_DOTNET_SDK_VERSION` in `linux-build-common.yml` aligned with `global.json`. NUKE source/dependency-only changes do not require new images.
2. Push the branch. Image checks, producers and managed-test jobs resolve the same image references directly from their checkout; no metadata job or artifact is needed. `LINUX_CI_IMAGE_BASE` overrides are forwarded through the nested test triggers.
3. `check-linux-ci-images-x64` and `check-linux-ci-images-arm64` inspect every expected image manifest for their architecture before its producers start. They are read-only, use the same inventory as publication, and have no dependency on the other architecture's check. Windows jobs do not depend on them.
4. If a check reports missing images, review the changes and run the matching toolchain-family entries in the root pipeline. On the first publication or when shared inputs change, all publication entries may be needed. Publication requires CI Identity registry access; do not pass registry credentials into image layers.
5. Wait for publication to succeed, retry the failed architecture check, then retry any skipped consumers. Retrying a check never builds or publishes images. Authentication or connectivity errors may not require rebuilding. A partial publication can be retried: images already pushed are skipped.
6. Validate managed and native unit-test suites on x64/ARM64 across both libc variants, and universal builds on both architectures. Inspect image pull/local-build time and cache hits, runtime coverage, diagnostics and CI Visibility. Publishing images alone does not establish test parity.

If publication runs out of Docker disk space, inspect the storage diagnostics. Retry only the failed toolchain entry; completed registry tags are reused. If a single toolchain still cannot fit in a fresh job, raise the job's storage requirement with CI Infrastructure rather than pruning a shared runner or changing the compiler baseline.
