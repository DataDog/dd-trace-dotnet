#!/usr/bin/env bash
# Run from the repository root in the Universal builder after publishing.
# Pass an existing scratch directory. Only copies under that directory are modified.
set -euo pipefail

case "$(uname -m)" in
    x86_64) rid=linux-musl-x64; other_machine='\xb7\x00' ;; # EM_AARCH64
    aarch64) rid=linux-musl-arm64; other_machine='\x3e\x00' ;; # EM_X86_64
    *) exit 1 ;;
esac

source_dir="artifacts/monitoring-home/$rid"
home=$(mktemp -d "${1:?Pass a scratch directory}/universal.XXXXXXXX")
mkdir "$home/$rid"
loader=Datadog.Trace.ClrProfiler.Native.so
wrapper=Datadog.Linux.ApiWrapper.x64.so
validate() {
    dotnet /build/bin/Debug/_build.dll ValidatePublishedUniversal --monitoring-home "$home"
}

reject() {
    local output
    if output=$(validate 2>&1) || [[ $output != *"$1"* || $output != *"$2"* ]]; then
        printf 'Expected failure for %s containing %s:\n%s\n' "$1" "$2" "$output" >&2
        exit 1
    fi
    printf 'Rejected %s: %s\n' "$1" "$2"
}

reject "$loader" "Missing published"
cp "$source_dir/$loader" "$home/$rid/"
reject "$wrapper" "Missing published"
cp "$source_dir/$wrapper" "$home/$rid/"
validate # Neither published library has a NEEDED entry.

file="$home/$rid/$loader"
printf 'not an ELF' > "$file"
reject "$loader" "ELF magic"
ar rcs "$home/loader.a" "$source_dir/$loader"
cp "$home/loader.a" "$file"
reject "$loader" "ELF magic"
gcc -c -x c -o "$file" - <<< 'int probe;'
reject "$loader" "ELF Type"
cp "$source_dir/$loader" "$file"
printf '%b' "$other_machine" | dd of="$file" bs=1 seek=18 conv=notrunc status=none
reject "$loader" "Machine"
cp "$source_dir/$loader" "$file"

# Corrupt only the runtime pointer. The section table used by nm stays intact.
python3 - "$file" <<'PY'
import struct
import subprocess
import sys

headers = subprocess.check_output(["readelf", "-lW", sys.argv[1]], text=True)
dynamic = next(line.split() for line in headers.splitlines() if line.strip().startswith("DYNAMIC "))
with open(sys.argv[1], "r+b") as library:
    library.seek(int(dynamic[1], 16))
    for _ in range(int(dynamic[4], 16) // 16):
        tag, _ = struct.unpack("<QQ", library.read(16))
        if tag == 6:  # DT_SYMTAB
            library.seek(-8, 1)
            library.write(struct.pack("<Q", 0xffffffffffffffff))
            break
    else:
        raise RuntimeError("Fixture has no DT_SYMTAB")
PY
reject "$loader" "DT_SYMTAB"
cp "$source_dir/$loader" "$file"

file="$home/$rid/$wrapper"
for dependency in libc.so.6 "libc.musl-$(uname -m).so.1" libstdc++.so.6 libc++.so.1 libunexpected.so; do
    cp "$source_dir/$wrapper" "$file"
    patchelf --add-needed "$dependency" "$file"
    reject "$wrapper" "$dependency"
done

for tag in filter auxiliary; do
    gcc -nostdlib -shared -Wl,--"$tag"=libstdc++.so.6 -x c -o "$file" - <<< 'int probe;'
    reject "$wrapper" "(${tag^^})"
done

cp "$source_dir/$wrapper" "$file"
patchelf --set-rpath /unexpected "$file"
reject "$wrapper" "(RUNPATH)"
cp "$source_dir/$wrapper" "$file"
patchelf --force-rpath --set-rpath /unexpected "$file"
reject "$wrapper" "(RPATH)"

# Leave the versioned import but remove the dependency so only the symbol check can catch it.
gcc -shared -fPIC -nostdlib -x c - -lc -o "$file" <<'EOF'
extern int puts(const char *);
int probe(void) { return puts("probe"); }
EOF
patchelf --remove-needed libc.so.6 "$file"
reject "$wrapper" "puts@GLIBC_"
