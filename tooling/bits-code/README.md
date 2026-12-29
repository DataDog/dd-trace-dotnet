# Bits Code environment

The hook scripts live here so toolchain and dependency changes can be reviewed
with the repository. This migration follows
[dd-trace-java#13959](https://github.com/DataDog/dd-trace-java/pull/13959).

## Hooks

Run from the repository root in the standard Linux Bits Code sandbox:

| Setting | Command |
| --- | --- |
| Setup Script | `bash tooling/bits-code/setup.sh` |

Setup installs the SDK selected by `global.json`, the existing test runtime
matrix, and Azure Functions Core Tools on x86_64, then restores the Nuke and
managed build dependencies. It preserves the existing setup behavior.
The standard sandbox must supply Python 3, curl, unzip, CMake, Clang, Make,
Git, autoconf, libtool, and the Linux native development headers.

There is no repository update hook in this migration; no update hook was
configured. The installer leaves that setting unchanged.

## Install or update the hook configuration

Use Python 3.9+ and `dd-auth` on a maintainer machine with access to the
repository's Bits Code environment. Choose your Datadog organization explicitly:

```bash
python3 tooling/bits-code/install.py --domain app.datadoghq.com
python3 tooling/bits-code/install.py --domain app.datadoghq.com \
  --apply --backup "$HOME/dd-trace-dotnet-bits-code-before.json"
```

The first command previews the hook commands. The second saves them after
creating a new backup with mode 0600; an existing backup is never overwritten.
Keep the backup outside the checkout: it contains the previous scripts and
plain-text variables. It contains secret names, not secret values.

The installer obtains a short-lived credential through `dd-auth`, preserves
setup variables, secret references, suppressed inherited keys, and network
settings, and leaves snapshot enablement and agent-only settings untouched.
Organization defaults are never copied into repository overrides.
It checks for concurrent changes before saving and verifies the returned
configuration. Re-running it after installation performs no write.
The API has no atomic conditional update, so avoid simultaneous settings edits.

This helper uses the current Bits Code UI API. If it changes or access fails,
stop and use the repository environment settings instead. Never put credentials,
private variable values, or organization defaults into these scripts.

## Activation and rollback

1. Keep the existing live hook commands until this change is available on every
   revision that the hooks can check out. An older branch without these files
   cannot run the new entry point.
2. Review the preview and backup, then install the commands. Saving configuration
   can create an environment version; it does not prove that setup succeeds.
3. Validate a fresh Bits Code setup and a restored snapshot on the intended
   branch, then run a focused build or test. Record the revision and results.
4. To roll back, restore the previous hook commands from the backup in the
   environment settings, preserving any later variables, secrets, and policy.

## Validation and maintenance

```bash
bash -n tooling/bits-code/setup.sh
python3 -m unittest discover -s tooling/bits-code -p 'test_*.py'
```

The offline checks exercise preview, preservation, backup, repeat installation,
and concurrent-change handling. They do not install tools, write live settings,
or validate a real Bits Code sandbox.

When toolchain versions, restore targets, dependencies, repository paths, or
network requirements change, review these hooks and update these instructions.
Keep credentials and policy in Bits Code settings. See
[environment setup](https://docs.datadoghq.com/bits_ai/bits_code/setup/#environment-setup).
