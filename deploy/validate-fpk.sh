#!/usr/bin/env bash
set -Eeuo pipefail

script_dir=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
source "$script_dir/image-digest.sh"

usage() {
    cat <<'EOF'
Usage: deploy/validate-fpk.sh PACKAGE [EXPECTED_PLATFORM] [EXPECTED_IMAGE_DIGEST]

Validate the repository-owned structure of an fnOS FPK produced by fnpack.
This does not install the package or replace target-device validation.
EOF
}

if (($# < 1 || $# > 3)); then
    usage >&2
    exit 2
fi

package=$1
expected_platform=${2:-}
expected_image=${3:-}
if (($# == 3)) && ! is_image_digest_reference "$expected_image"; then
    printf '%s\n' 'Invalid expected Compose image digest' >&2
    exit 2
fi
test -f "$package" || { printf 'missing FPK: %s\n' "$package" >&2; exit 1; }

archive_list=$(tar -tzf "$package")
contains() {
    printf '%s\n' "$archive_list" | grep -Fxq "$1"
}

for entry in ICON.PNG ICON_256.PNG app.tgz manifest cmd/main cmd/install_init \
    cmd/install_callback cmd/upgrade_init cmd/upgrade_callback \
    cmd/uninstall_init cmd/uninstall_callback cmd/config_init cmd/config_callback \
    cmd/sync_script_access config/privilege config/resource wizard wizard/install; do
    if [[ "$entry" == wizard ]] && contains wizard/; then
        continue
    fi
    contains "$entry" || { printf 'FPK missing entry: %s\n' "$entry" >&2; exit 1; }
done

manifest=$(tar -xOf "$package" manifest)
for required in \
    '^appname[[:space:]]*=[[:space:]]*multifunplayer$' \
    '^version[[:space:]]*=[[:space:]]*[0-9]+\.[0-9]+\.[0-9]+$' \
    '^service_port[[:space:]]*=[[:space:]]*8081$' \
    '^desktop_uidir[[:space:]]*=[[:space:]]*ui$' \
    '^micro_app[[:space:]]*=[[:space:]]*true$'; do
    printf '%s\n' "$manifest" | grep -Eq "$required" || {
        printf 'FPK manifest check failed: %s\n' "$required" >&2
        exit 1
    }
done

if [[ -n "$expected_platform" ]]; then
    printf '%s\n' "$manifest" | grep -Eq "^platform[[:space:]]*=[[:space:]]*$expected_platform$" || {
        printf 'FPK platform mismatch: expected %s\n' "$expected_platform" >&2
        exit 1
    }
fi

app_archive=$(mktemp)
cleanup() {
    rm -f "$app_archive"
}
trap cleanup EXIT
tar -xOf "$package" app.tgz > "$app_archive"
app_list=$(tar -tzf "$app_archive")
app_contains() {
    printf '%s\n' "$app_list" | grep -Fxq "$1"
}

for entry in docker/docker-compose.yaml ui/config ui/images/icon_64.png ui/images/icon_256.png; do
    app_contains "$entry" || { printf 'FPK app.tgz missing entry: %s\n' "$entry" >&2; exit 1; }
done

app_compose=$(tar -xOzf "$app_archive" docker/docker-compose.yaml)
mapfile -t compose_images < <(printf '%s\n' "$app_compose" | sed -nE 's/^[[:space:]]*image:[[:space:]]+([^[:space:]]+)[[:space:]]*$/\1/p')
image_line_count=$(printf '%s\n' "$app_compose" | grep -Ec '^[[:space:]]*image:' || :)
if ((${#compose_images[@]} != 1 || image_line_count != 1)); then
    printf '%s\n' 'FPK must contain exactly one unambiguous Compose image entry' >&2
    exit 1
fi
actual_image=${compose_images[0]}
if [[ -n "$expected_image" && "$actual_image" != "$expected_image" ]]; then
    printf 'FPK image mismatch: expected %s, got %s\n' "$expected_image" "$actual_image" >&2
    exit 1
fi
if [[ "$actual_image" != '${MFP_IMAGE:-multifunplayer:local}' ]] && ! is_image_digest_reference "$actual_image"; then
    printf '%s\n' 'FPK Compose image must be a literal digest or the development override' >&2
    exit 1
fi
for required in \
    'read_only: true' \
    '/tmp:rw,noexec,nosuid,size=32m' \
    'no-new-privileges:true' \
    'stop_grace_period: 120s' \
    'target: /scripts/external' \
    'cpus: "2.0"' \
    'memory: 512M'; do
    printf '%s\n' "$app_compose" | grep -Fq -- "$required" || {
        printf 'FPK Compose security check failed: %s\n' "$required" >&2
        exit 1
    }
done
if printf '%s\n' "$app_compose" | grep -Eq '^[[:space:]]*privileged:'; then
    printf '%s\n' 'FPK Compose security check failed: privileged mode is enabled' >&2
    exit 1
fi

printf 'FPK valid: %s\n' "$package"
