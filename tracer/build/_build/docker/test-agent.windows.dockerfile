# The smoke tests override this with an ltsc2025 image (see SmokeTestRunner.Builder.cs), because they run on
# Windows Server 2025 hosts. The default must stay ltsc2022 for the MSI integration tests, which use this file via
# docker-compose.windows.yml on Windows Server 2022 hosts, which can't run ltsc2025 containers.
ARG BASE_IMAGE=python:3.10.5-windowsservercore-ltsc2022
FROM ${BASE_IMAGE}

WORKDIR /

# Pin to older test agent versions to try to avoid breakages in the future
RUN pip install --no-cache-dir "ddapm-test-agent==1.32.0" "ddsketch==3.0.1" "ddsketch[serialization]==3.0.1"

ENTRYPOINT [ "ddapm-test-agent", "--port=8126" ]