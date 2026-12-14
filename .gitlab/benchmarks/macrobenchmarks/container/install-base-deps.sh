#!/usr/bin/env bash

set -ex

if [ -z "$PYENV_ROOT" ]; then
   echo "FAIL! Make sure PYENV_ROOT is set!"
   exit 1
fi

apt-get update \
    && apt-get -y install --no-install-recommends \
        apt-transport-https \
        ca-certificates \
        openssl \
        tzdata \
        git \
        openssh-client \
        zip \
        curl \
        jq \
        curl \
        unzip \
        hwinfo procps \
        build-essential \
        uuid-runtime \
        apache2-utils \
        make libssl-dev zlib1g-dev \
        libbz2-dev libreadline-dev libsqlite3-dev wget curl llvm \
        libncursesw5-dev xz-utils tk-dev libxml2-dev libxmlsec1-dev libffi-dev liblzma-dev \
    && apt-get -y clean \
    && rm -rf /var/lib/apt/lists/*

[[ -d /pyenv ]] || git clone --depth 1 https://github.com/pyenv/pyenv.git --branch "v2.4.0" --single-branch /pyenv
eval "$(pyenv init -)"
pyenv install -f "$PYTHON_VERSION" && pyenv global "$PYTHON_VERSION"

pip install awscli
pip3 install -f virtualenv setuptools

echo "Copying bp-install from benchmarking-platform-tools repo..."

if [ ! -d "/tmp/benchmarking-platform-tools" ]; then
  if [ -n "$CI_JOB_TOKEN" ]; then
    # Keep the token out of the build log.
    set +x
    git clone https://gitlab-ci-token:${CI_JOB_TOKEN}@gitlab.ddbuild.io/DataDog/benchmarking-platform-tools /tmp/benchmarking-platform-tools
    set -x
  else
    mkdir -p ~/.ssh && ssh-keyscan -t rsa github.com >> ~/.ssh/known_hosts
    git clone git@github.com:DataDog/benchmarking-platform-tools /tmp/benchmarking-platform-tools
  fi
fi

mkdir -p /app
cp -r /tmp/benchmarking-platform-tools/images/templates/linux/bp-install /app/bp-install

cp -r /tmp/benchmarking-platform-tools/bp-runner /app/bp-runner
cd /app/bp-runner
./install.sh

# The clone keeps the token in its git config; drop it before the layer is committed.
cd /
rm -rf /tmp/benchmarking-platform-tools

echo "Success!"
