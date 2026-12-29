#!/usr/bin/env bash
# Run-BtrfsTests.sh — strict, self-contained loopback-btrfs feature test runner for Starry (Linux).
#
# One-line usage (from the repository root, after `dotnet build Starry.sln -c Release -warnaserror`):
#   bash scripts/ci/Run-BtrfsTests.sh --size-mb 1024
#
# Isolation contract:
#   * Works only inside one freshly created, exclusive $HOME/ff-grand-<GUID> (real home from
#     getent, 0700, same filesystem). The sparse image, the btrfs mountpoint, HOME/XDG/TMPDIR for
#     the test process and all logs live inside that root. Nothing is written anywhere else.
#   * One loop device is allocated for that image. mkfs.btrfs runs only after the loop BACK-FILE is
#     verified to be exactly our image; unmount/detach/delete re-check the same. No other loop,
#     block device or mount is touched. No /etc/fstab, mtab, mount propagation or btrfs global
#     settings are written.
#   * Identity (guid/nonce/dev/ino/uid/boot) is kept in <root>/.ff-grand-identity. Unmount, image
#     removal and root deletion refuse to proceed on any identity mismatch, residual mount, loop
#     or process; the root is kept for diagnosis instead of being deleted.
#   * Test executables always run as the invoking (unprivileged) user in a private HOME/XDG/TMPDIR
#     and in their own session/process group (setsid); only losetup/mkfs/mount/umount/chown are
#     elevated via `sudo -n`. Missing tools or privileges are reported as an explicit UNAVAILABLE
#     exit code.
#
# Exit codes: 0 pass; 2 usage/environment; 3 tools missing; 4 root/passwordless-sudo missing;
#             5 test failure; 6 cleanup verification failed (root kept); 7 safety refusal.
#
# The test CLI contract is `--btrfs <absolute mount dir>`; by default every test project whose
# Program.cs advertises --btrfs is run (the core Starry.Tests is required). Extra arguments after
# `--` are appended to each test invocation.
set -euo pipefail
umask 077
export LC_ALL=C

SCRIPT_DIR=$(CDPATH= cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
REPO=$(CDPATH= cd -- "$SCRIPT_DIR/../.." && pwd)
SIZE_MB=1024
TEST_TIMEOUT=1800
PROJECTS=auto
MOUNT_OPTIONS=noatime
CONFIG=Release
CHECK_ONLY=0
TEST_ARGS=()

ROOT=""
ROOT_CREATED=0
CLEANED=0
GUID=""
NONCE=""
BOOT_ID=""
ROOT_DEV=""
ROOT_INO=""
IMAGE=""
IMAGE_DEV=""
IMAGE_INO=""
LOOP=""
MOUNT_ID=""
MNT=""
HOME_DIR=""
TMP_DIR=""
LOGS=""
TEST_PGIDS=()
DOTNET_BIN=""

say() { printf '[starry-btrfs] %s\n' "$*"; }
die_usage() { say "ERROR: $*"; exit 2; }
die_tools() { say "BTRFS_UNAVAILABLE: $*"; exit 3; }
die_priv() { say "BTRFS_UNAVAILABLE: $*"; exit 4; }
die_env() { say "ERROR: $*"; exit 2; }
die_tests() { say "FAIL: $*"; exit 5; }
die_safety() { say "REFUSED: $*"; exit 7; }

usage() {
    cat <<'EOF'
Usage: bash scripts/ci/Run-BtrfsTests.sh [options] [-- <test args>]

Options:
  --size-mb N          sparse btrfs image size in MiB (>=128, default 1024)
  --mount-options OPTS per-invocation mount options for -t btrfs (default: noatime)
  --projects LIST      auto (default: every tests/*/Program.cs advertising --btrfs),
                       all (tests/Starry.Tests tests/Starry.Store.Tests) or space-separated paths
  --timeout SECONDS    per-project timeout (default 1800)
  --config NAME        build configuration holding the test dlls (default Release)
  --repo PATH          repository root (default: this script's ../..)
  --check              only verify OS/tools/privileges/root filesystem and exit
  -h, --help           show this help

Exit codes: 0 pass; 2 usage/environment; 3 tools missing; 4 root/sudo -n missing;
            5 test failure; 6 cleanup verification failed (root kept); 7 safety refusal.
EOF
}

while (($#)); do
    case "$1" in
        --size-mb) [[ $# -ge 2 ]] || die_usage "--size-mb needs a value"; SIZE_MB=$2; shift 2 ;;
        --mount-options) [[ $# -ge 2 ]] || die_usage "--mount-options needs a value"; MOUNT_OPTIONS=$2; shift 2 ;;
        --projects) [[ $# -ge 2 ]] || die_usage "--projects needs a value"; PROJECTS=$2; shift 2 ;;
        --timeout) [[ $# -ge 2 ]] || die_usage "--timeout needs a value"; TEST_TIMEOUT=$2; shift 2 ;;
        --config) [[ $# -ge 2 ]] || die_usage "--config needs a value"; CONFIG=$2; shift 2 ;;
        --repo) [[ $# -ge 2 ]] || die_usage "--repo needs a value"; REPO=$2; shift 2 ;;
        --check) CHECK_ONLY=1; shift ;;
        -h|--help) usage; exit 0 ;;
        --) shift; TEST_ARGS=("$@"); break ;;
        *) die_usage "unknown option: $1" ;;
    esac
done

[[ $SIZE_MB =~ ^[0-9]+$ ]] && ((SIZE_MB >= 128)) || die_usage "--size-mb must be an integer >= 128"
[[ $TEST_TIMEOUT =~ ^[0-9]+$ ]] && ((TEST_TIMEOUT >= 60)) || die_usage "--timeout must be an integer >= 60"
[[ $MOUNT_OPTIONS =~ ^[A-Za-z0-9_,=:.+-]+$ ]] || die_usage "invalid --mount-options value"
[[ $CONFIG =~ ^[A-Za-z]+$ ]] || die_usage "invalid --config value"
REPO=$(CDPATH= cd -- "$REPO" && pwd)
[ -f "$REPO/Starry.sln" ] || die_usage "not a Starry repository (missing Starry.sln): $REPO"

[ "$(uname -s)" = Linux ] || die_env "loopback btrfs tests require Linux (CI Ubuntu or WSL2)"

have() { command -v "$1" >/dev/null 2>&1; }
for tool in losetup setsid mkfs.btrfs mount umount findmnt mountpoint truncate stat realpath df getent awk sed grep tr head tail chmod chown rmdir rm env date; do
    have "$tool" || die_tools "missing '$tool' (install util-linux, coreutils and btrfs-progs)"
done

# ---- privileges -------------------------------------------------------------
if [[ $EUID -eq 0 ]]; then
    SUDO=()
elif have sudo && sudo -n true >/dev/null 2>&1; then
    SUDO=(sudo -n)
else
    die_priv "needs root or passwordless sudo (sudo -n) for losetup/mkfs.btrfs/mount; run 'sudo -v' first or use a CI runner with passwordless sudo"
fi
run_priv() { if [[ $EUID -eq 0 ]]; then "$@"; else "${SUDO[@]}" "$@"; fi; }

# ---- .NET -------------------------------------------------------------------
DOTNET_BIN=$(command -v dotnet 2>/dev/null || true)
if [[ -z $DOTNET_BIN ]]; then
    real_home_for_dotnet=$(getent passwd "$(id -u)" | cut -d: -f6)
    if [[ -n $real_home_for_dotnet && -x "$real_home_for_dotnet/.dotnet/dotnet" ]]; then
        DOTNET_BIN="$real_home_for_dotnet/.dotnet/dotnet"
    fi
fi
[[ -n $DOTNET_BIN ]] || die_tools "dotnet SDK not found (install .NET 11 or add it to PATH)"

# ---- real home and filesystem checks ---------------------------------------
HOME_REAL=$(getent passwd "$(id -u)" | cut -d: -f6)
[[ -n $HOME_REAL && -d $HOME_REAL ]] || die_env "cannot resolve the real home directory for uid $(id -u)"
HOME_REAL=$(realpath -e -- "$HOME_REAL") || die_env "cannot canonicalize home directory"
case "$HOME_REAL" in
    /|/tmp|/tmp/*|/var/tmp|/var/tmp/*|/dev/shm|/dev/shm/*|/run|/run/*|/mnt|/mnt/*|/media|/media/*)
        die_env "refusing to place the btrfs image under $HOME_REAL (use a real ext4/xfs/btrfs home)" ;;
esac
[[ -O $HOME_REAL && -d $HOME_REAL ]] || die_env "home is not a directory owned by the current user: $HOME_REAL"
HOME_FSTYPE=$(findmnt -rn -o FSTYPE -T "$HOME_REAL" | head -n 1)
case "$HOME_FSTYPE" in
    ""|tmpfs|ramfs|devtmpfs|9p|drvfs|vfat|msdos|ntfs|ntfs3|cifs|smb3|nfs|nfs4|fuse|fuseblk)
        die_env "home filesystem '$HOME_FSTYPE' cannot host the loopback image; use ext4/xfs/btrfs" ;;
esac
AVAIL_KB=$(df -Pk -- "$HOME_REAL" | awk 'NR==2 {print $4}')
REQUIRED_KB=$(( SIZE_MB * 1024 + 262144 ))
if [[ -z $AVAIL_KB ]] || (( AVAIL_KB < REQUIRED_KB )); then
    die_env "need at least $(( REQUIRED_KB / 1024 )) MiB free under $HOME_REAL (have ${AVAIL_KB:-0} KiB)"
fi

say "host: os=Linux uid=$(id -u) home=$HOME_REAL fstype=$HOME_FSTYPE free_mib=$(( AVAIL_KB / 1024 )) image_mib=$SIZE_MB"
say "tools: $(losetup --version 2>/dev/null | head -n 1 || echo losetup=unknown); $(mkfs.btrfs --version 2>/dev/null | head -n 1 || echo mkfs.btrfs=unknown); $("$DOTNET_BIN" --version 2>/dev/null | head -n 1 || echo dotnet=unknown)"
if (( CHECK_ONLY )); then
    say "BTRFS_READY"
    exit 0
fi

# ---- process helpers (read-only /proc; no environ reads) -------------------
ANCESTORS=" "
p=$$
while (( p > 1 )); do
    ANCESTORS+="$p "
    ppid=$(sed 's/^.*) //' "/proc/$p/stat" 2>/dev/null | awk '{print $2}')
    [[ $ppid =~ ^[0-9]+$ ]] || break
    p=$ppid
done
OWN_PGID=$(sed 's/^.*) //' "/proc/$$/stat" 2>/dev/null | awk '{print $3}' || true)

proc_matches_root() {
    local root=$1 pid dir hit arg cwd target f
    for dir in /proc/[0-9]*; do
        pid=${dir##*/}
        case "$ANCESTORS" in *" $pid "*) continue ;; esac
        hit=0
        if [[ -r $dir/cmdline ]]; then
            while IFS= read -r -d '' arg; do
                case "$arg" in "$root"|"$root"/*) hit=1; break ;; esac
            done < "$dir/cmdline"
        fi
        if (( hit == 0 )); then
            cwd=$(readlink -- "$dir/cwd" 2>/dev/null || true)
            cwd=${cwd% (deleted)}
            case "$cwd" in "$root"|"$root"/*) hit=1 ;; esac
        fi
        if (( hit == 0 )) && [[ -d $dir/fd ]]; then
            for f in "$dir"/fd/*; do
                target=$(readlink -- "$f" 2>/dev/null || true)
                target=${target% (deleted)}
                case "$target" in "$root"|"$root"/*) hit=1; break ;; esac
            done
        fi
        if (( hit == 1 )); then printf '%s ' "$pid"; fi
    done
}

group_members() {
    local pgid=$1 pid dir rest state pgrp
    for dir in /proc/[0-9]*; do
        pid=${dir##*/}
        case "$ANCESTORS" in *" $pid "*) continue ;; esac
        rest=$(sed 's/^.*) //' "$dir/stat" 2>/dev/null || true)
        [[ -n $rest ]] || continue
        state=$(printf '%s\n' "$rest" | awk '{print $1}')
        pgrp=$(printf '%s\n' "$rest" | awk '{print $3}')
        [[ $state == Z ]] && continue
        [[ $pgrp == "$pgid" ]] && printf '%s ' "$pid"
    done
}

kill_group() {
    local pgid=$1 signal=$2
    [[ -n $pgid ]] || return 0
    kill -"$signal" -- "-$pgid" 2>/dev/null || true
}

wait_group_gone() {
    local pgid=$1 n=0
    while (( n < 50 )); do
        [[ -z $(group_members "$pgid") ]] && return 0
        sleep 0.1
        n=$(( n + 1 ))
    done
    return 1
}

stop_test_groups() {
    local pgid
    for pgid in "${TEST_PGIDS[@]:-}"; do
        [[ -n $pgid ]] || continue
        kill_group "$pgid" TERM
    done
    sleep 1
    for pgid in "${TEST_PGIDS[@]:-}"; do
        [[ -n $pgid ]] || continue
        if ! wait_group_gone "$pgid"; then
            kill_group "$pgid" KILL
            wait_group_gone "$pgid" || true
        fi
    done
}

# ---- mount helpers (read-only /proc/self/mountinfo) ------------------------
mount_entry() {
    awk -v mp="$1" 'BEGIN{FS=" - "} NF>1 { split($1,l," "); p=l[5]; gsub(/\\040/," ",p); gsub(/\\011/,"\t",p); if (p==mp) { split($2,r," "); print l[1]"\t"r[1]"\t"r[2]"\t"l[3]; exit } }' /proc/self/mountinfo
}

mounts_under() {
    awk -v root="$1" 'BEGIN{FS=" - "} NF>1 { split($1,l," "); p=l[5]; gsub(/\\040/," ",p); gsub(/\\011/,"\t",p); if (p==root || index(p,root"/")==1) print p }' /proc/self/mountinfo
}

mount_sources() {
    # right-hand side of mountinfo is: <fstype> <mount source> <super options>
    awk 'BEGIN{FS=" - "} NF>1 { split($2,r," "); print r[2] }' /proc/self/mountinfo
}

# ---- identity ---------------------------------------------------------------
identity_file() { printf '%s/.ff-grand-identity' "$ROOT"; }

write_identity() {
    local ident
    ident=$(identity_file)
    (
        umask 077
        printf '%s\n' \
            "root=$ROOT" "guid=$GUID" "nonce=$NONCE" "dev=$ROOT_DEV" "ino=$ROOT_INO" \
            "uid=$(id -u)" "gid=$(id -g)" "fstype=$HOME_FSTYPE" "boot=$BOOT_ID" \
            "created_utc=$(date -u +%FT%TZ)" "module=starry-btrfs" > "$ident"
    ) || die_safety "cannot write identity file under $ROOT"
    chmod 600 -- "$ident" || die_safety "cannot chmod identity file"
    [[ -f $ident && ! -L $ident && $(stat -c %u -- "$ident") == "$(id -u)" ]] \
        || die_safety "identity file is not a regular file owned by the current user: $ident"
}

verify_identity() {
    local ident k v
    ident=$(identity_file)
    [[ -d $ROOT && ! -L $ROOT ]] || return 1
    [[ $(stat -c '%d %i %u %a' -- "$ROOT") == "$ROOT_DEV $ROOT_INO $(id -u) 700" ]] || return 1
    [[ -f $ident && ! -L $ident && $(stat -c '%u %a' -- "$ident") == "$(id -u) 600" ]] || return 1
    local -A id=()
    while IFS='=' read -r k v; do
        [[ -n $k ]] && id["$k"]=$v
    done < "$ident"
    [[ ${id[root]:-} == "$ROOT" && ${id[guid]:-} == "$GUID" && ${id[nonce]:-} == "$NONCE" ]] || return 1
    [[ ${id[dev]:-} == "$ROOT_DEV" && ${id[ino]:-} == "$ROOT_INO" && ${id[uid]:-} == "$(id -u)" ]] || return 1
    if [[ -n $BOOT_ID && -n ${id[boot]:-} && ${id[boot]} != "$BOOT_ID" ]]; then return 1; fi
    return 0
}

# ---- cleanup (identity-checked unmount/detach/delete + residual verification) ----
# shellcheck disable=SC2317  # invoked by the EXIT trap
cleanup() {
    local rc=$?
    set +e
    if [[ $CLEANED -eq 1 ]]; then return; fi
    CLEANED=1
    [[ $ROOT_CREATED -eq 1 ]] || exit "$rc"

    local problems=()
    local ident_ok=0
    if verify_identity; then ident_ok=1; else problems+=("identity"); fi

    stop_test_groups
    sleep 0.2

    if (( ident_ok )); then
        # 1) Unmount our own mount only when the mount identity still matches.
        if [[ -n $(mount_entry "$MNT") ]]; then
            local entry mid fst src
            entry=$(mount_entry "$MNT")
            IFS=$'\t' read -r mid fst src _ <<<"$entry"
            if [[ $mid != "$MOUNT_ID" || $fst != btrfs || $src != "$LOOP" ]]; then
                problems+=("mount-identity")
            else
                local attempt ok=0
                for (( attempt = 1; attempt <= 20; attempt++ )); do
                    run_priv umount -- "$MNT" >/dev/null 2>&1 && { ok=1; break; }
                    sleep 0.5
                done
                (( ok )) || problems+=("umount")
            fi
            [[ -z $(mount_entry "$MNT") ]] || problems+=("umount-verify")
        fi

        # 2) Any other mount under the root is a residual; foreign mounts are never unmounted.
        local left_mounts
        left_mounts=$(mounts_under "$ROOT")
        [[ -z $left_mounts ]] || problems+=("mounts-under-root")

        # 3) Detach loops whose BACK-FILE is inside our root (and that no mount uses).
        local line dev back breal n gone cur
        while IFS= read -r line; do
            dev=""; back=""
            read -r dev back <<<"$line"
            [[ -n $dev && -n $back ]] || continue
            breal=$(realpath -e -- "$back" 2>/dev/null || true)
            case "$breal" in "$ROOT"|"$ROOT"/*) ;; *) continue ;; esac
            if mount_sources | grep -Fxq -- "$dev"; then problems+=("loop-mounted:$dev"); continue; fi
            if [[ $dev == "$LOOP" ]]; then
                cur=$(run_priv losetup --noheadings --output BACK-FILE -- "$dev" 2>/dev/null | tr -d '\r\n')
                [[ -n $cur && $(realpath -e -- "$cur" 2>/dev/null) == $(realpath -e -- "$IMAGE" 2>/dev/null) ]] \
                    || { problems+=("loop-backing:$dev"); continue; }
            fi
            run_priv losetup -d "$dev" >/dev/null 2>&1 || true
            n=0; gone=0
            while (( n < 20 )); do
                if [[ -z $(run_priv losetup --noheadings --output BACK-FILE -- "$dev" 2>/dev/null | tr -d '\r\n') ]]; then gone=1; break; fi
                sleep 0.2; n=$(( n + 1 ))
            done
            (( gone )) || problems+=("loop-detach:$dev")
        done < <(run_priv losetup --list --noheadings --output NAME,BACK-FILE 2>/dev/null | sed '/^$/d')

        # 4) Remove the image only when no loop uses it and its identity still matches.
        if [[ -e $IMAGE || -L $IMAGE ]]; then
            if run_priv losetup --noheadings --output BACK-FILE -- "$LOOP" 2>/dev/null | grep -q .; then
                problems+=("image-busy")
            else
                local st
                st=$(stat -c '%d %i %F' -- "$IMAGE" 2>/dev/null || true)
                if [[ $st != "$IMAGE_DEV $IMAGE_INO regular file" ]]; then
                    problems+=("image-identity")
                else
                    rm -f -- "$IMAGE" || problems+=("image-remove")
                    [[ ! -e $IMAGE && ! -L $IMAGE ]] || problems+=("image-verify")
                fi
            fi
        fi

        # 5) Empty mountpoint only.
        if [[ -d $MNT ]]; then
            rmdir -- "$MNT" 2>/dev/null || problems+=("mountpoint-rmdir")
        fi

        # 6) No processes still referencing the root (self/ancestors excluded; no environ reads).
        local procs
        procs=$(proc_matches_root "$ROOT")
        [[ -z $procs ]] || problems+=("processes:${procs// /,}")
    fi

    # 7) Delete by identity only when nothing remains.
    if (( ident_ok )) && [[ ${#problems[@]} -eq 0 ]]; then
        if verify_identity && [[ -z $(mounts_under "$ROOT") ]]; then
            rm -rf --one-file-system -- "$ROOT" || true
            [[ ! -e $ROOT && ! -L $ROOT ]] || problems+=("root-delete")
        else
            problems+=("identity-before-delete")
        fi
    fi

    if [[ ${#problems[@]} -eq 0 && ! -e $ROOT ]]; then
        say "CLEAN root=absent mounts=0 loops=0 processes=0 identity=ok"
        exit "$rc"
    fi
    say "RESIDUAL problems=${problems[*]:-none} KEEP_ROOT=$ROOT"
    exit 6
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

# ---- create the exclusive root ---------------------------------------------
GUID=$(tr -d '-' < /proc/sys/kernel/random/uuid)
NONCE=$(tr -d '-' < /proc/sys/kernel/random/uuid)
BOOT_ID=$(tr -d '-' < /proc/sys/kernel/random/boot_id 2>/dev/null || true)
ROOT="$HOME_REAL/ff-grand-$GUID"

mkdir -m 700 -- "$ROOT" 2>/dev/null || die_safety "cannot atomically create a fresh root (already exists?): $ROOT"
ROOT_CREATED=1
chmod 700 -- "$ROOT" || die_safety "cannot chmod root"
[[ ! -L $ROOT && $(realpath -e -- "$ROOT") == "$ROOT" ]] || die_safety "root is not a plain directory"
ROOT_DEV=$(stat -c %d -- "$ROOT")
ROOT_INO=$(stat -c %i -- "$ROOT")
[[ $(stat -c '%u %a' -- "$ROOT") == "$(id -u) 700" ]] || die_safety "root owner/mode is not $(id -u)/700"
write_identity
say "root: $ROOT dev=$ROOT_DEV ino=$ROOT_INO guid=$GUID"

IMAGE="$ROOT/image.btrfs"
MNT="$ROOT/mnt"
HOME_DIR="$ROOT/home"
TMP_DIR="$ROOT/tmp"
LOGS="$ROOT/logs"
for dir in "$MNT" "$HOME_DIR" "$TMP_DIR" "$LOGS" "$ROOT/xdg" "$ROOT/xdg/r" "$ROOT/xdg/c" "$ROOT/xdg/cache" "$ROOT/xdg/d" "$ROOT/xdg/s" "$ROOT/dotnet-home"; do
    mkdir -m 700 -- "$dir" 2>/dev/null || die_safety "cannot create $dir"
    [[ -d $dir && ! -L $dir && $(stat -c '%u %a' -- "$dir") == "$(id -u) 700" ]] \
        || die_safety "directory is not a private plain directory: $dir"
done
[[ -z $(mounts_under "$ROOT") ]] || die_safety "mount appeared under the fresh root"

# Fresh sparse regular file only; O_EXCL semantics via noclobber.
( set -o noclobber; : > "$IMAGE" ) || die_safety "image path already exists: $IMAGE"
[[ -f $IMAGE && ! -L $IMAGE && ! -s $IMAGE ]] || die_safety "image is not a fresh regular file"
read -r size blocks nlink owner dev < <(stat -c '%s %b %h %u %d' -- "$IMAGE")
[[ $size == 0 && $blocks == 0 && $nlink == 1 && $owner == "$(id -u)" && $dev == "$ROOT_DEV" ]] \
    || die_safety "image is not a fresh empty file on the root filesystem"
IMAGE_DEV=$dev
IMAGE_INO=$(stat -c %i -- "$IMAGE")
truncate -s "${SIZE_MB}M" -- "$IMAGE" || die_safety "cannot truncate image to ${SIZE_MB} MiB"
read -r size blocks dev ino < <(stat -c '%s %b %d %i' -- "$IMAGE")
[[ $size == $(( SIZE_MB * 1024 * 1024 )) && $blocks == 0 && $dev == "$IMAGE_DEV" && $ino == "$IMAGE_INO" ]] \
    || die_safety "image is not a sparse regular file after truncate"

# ---- loop device: only our image, exact BACK-FILE ---------------------------
LOOP=$(run_priv losetup --find --show -- "$IMAGE" 2>/dev/null) || die_safety "losetup --find --show failed"
LOOP=$(printf '%s' "$LOOP" | tr -d '\r\n')
[[ $LOOP =~ ^/dev/loop[0-9]+$ && -b $LOOP ]] || die_safety "unexpected loop device: '$LOOP'"
backing=$(run_priv losetup --noheadings --output BACK-FILE -- "$LOOP" 2>/dev/null | tr -d '\r\n')
[[ -n $backing && $(realpath -e -- "$backing") == $(realpath -e -- "$IMAGE") ]] \
    || die_safety "loop $LOOP is not backed by our image (got '${backing}')"
if mount_sources | grep -Fxq -- "$LOOP"; then
    die_safety "new loop $LOOP is already mounted"
fi
run_priv mkfs.btrfs -f -L starry-btrfs -- "$LOOP" >/dev/null || die_safety "mkfs.btrfs failed on $LOOP"
say "loop: $LOOP backed by image (verified BACK-FILE), formatted btrfs"

# ---- mount and verify mountinfo (mount_id + fstype + source; never loop mm vs fs mm) ----
[[ -z $(mount_entry "$MNT") ]] || die_safety "mountpoint is already mounted: $MNT"
mountpoint -q -- "$MNT" && die_safety "mountpoint command reports $MNT as mounted"
run_priv mount -t btrfs -o "$MOUNT_OPTIONS" -- "$LOOP" "$MNT" >/dev/null || die_safety "mount btrfs failed"
entry=$(mount_entry "$MNT")
[[ -n $entry ]] || die_safety "mount $MNT did not appear in /proc/self/mountinfo"
IFS=$'\t' read -r MOUNT_ID mnt_fstype mnt_source mnt_mm <<<"$entry"
[[ $mnt_fstype == btrfs && $mnt_source == "$LOOP" ]] \
    || die_safety "mountinfo mismatch: fstype=$mnt_fstype source=$mnt_source loop=$LOOP"
[[ $(stat -f -c %T -- "$MNT" 2>/dev/null) == btrfs ]] || die_safety "statfs does not report btrfs at $MNT"
if [[ -n $(mounts_under "$ROOT" | grep -Fxv -- "$MNT" || true) ]]; then
    die_safety "unexpected additional mounts under $ROOT"
fi
run_priv chown -- "$(id -u):$(id -g)" "$MNT" || die_safety "cannot chown the mountpoint to the test user"
[[ $(stat -c %u -- "$MNT") == "$(id -u)" ]] || die_safety "mountpoint is still not owned by the test user"
say "mounted: $MNT fstype=btrfs source=$LOOP mount_id=$MOUNT_ID fs_mm=$mnt_mm (tests run unprivileged; sudo -n only for mount ops)"

# ---- tests -----------------------------------------------------------------
PROJECTS_TO_RUN=()
detect_projects() {
    local p
    PROJECTS_TO_RUN=()
    if [[ $PROJECTS == auto ]]; then
        for p in tests/Starry.Tests tests/Starry.Store.Tests; do
            [[ -f $REPO/$p/Program.cs ]] || continue
            if grep -q -- '--btrfs' "$REPO/$p/Program.cs"; then PROJECTS_TO_RUN+=("$p"); fi
        done
        if (( ${#PROJECTS_TO_RUN[@]} == 0 )); then
            die_env "no test project advertises --btrfs yet (expected tests/Starry.Tests to accept --btrfs <dir>)"
        fi
    elif [[ $PROJECTS == all ]]; then
        for p in tests/Starry.Tests tests/Starry.Store.Tests; do
            [[ -f $REPO/$p/Program.cs ]] && PROJECTS_TO_RUN+=("$p")
        done
    else
        read -r -a PROJECTS_TO_RUN <<<"$PROJECTS"
    fi
    for p in "${PROJECTS_TO_RUN[@]:-}"; do
        [[ -n $p ]] || continue
        [[ -f $REPO/$p/Program.cs ]] || die_usage "unknown test project: $p"
    done
    return 0
}

run_project() {
    local project=$1
    local name dll log pid pgid start elapsed rc timed_out=0 cur mid
    name=$(basename -- "$project")
    dll="$REPO/$project/bin/$CONFIG/net11.0/$name.dll"
    [[ -f $dll ]] || die_env "missing $dll (run: dotnet build Starry.sln -c $CONFIG -warnaserror)"
    log="$LOGS/$name.log"
    cur=$(mount_entry "$MNT")
    mid=""
    [[ -n $cur ]] && IFS=$'\t' read -r mid _ _ _ <<<"$cur"
    [[ -n $cur && $mid == "$MOUNT_ID" ]] || die_safety "our mount disappeared before $name"
    say "running $name --btrfs $MNT"
    setsid env -C "$ROOT" \
        -u LAYERFS_BUILD -u LAYERFS_BUNDLE -u LAYERFS_ROOT -u LAYERFS_CALLER \
        HOME="$HOME_DIR" \
        XDG_RUNTIME_DIR="$ROOT/xdg/r" XDG_CONFIG_HOME="$ROOT/xdg/c" XDG_CACHE_HOME="$ROOT/xdg/cache" \
        XDG_DATA_HOME="$ROOT/xdg/d" XDG_STATE_HOME="$ROOT/xdg/s" \
        TMPDIR="$TMP_DIR" TMP="$TMP_DIR" TEMP="$TMP_DIR" \
        DOTNET_CLI_HOME="$ROOT/dotnet-home" DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1 \
        DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 MSBUILDDISABLENODEREUSE=1 \
        "$DOTNET_BIN" "$dll" --btrfs "$MNT" "${TEST_ARGS[@]}" >"$log" 2>&1 &
    pid=$!
    pgid=$(sed 's/^.*) //' "/proc/$pid/stat" 2>/dev/null | awk '{print $3}' || true)
    # Never negative-kill our own process group; setsid should give the test its own session/pgid.
    if [[ -z $pgid || $pgid == "$OWN_PGID" || $pgid == "$$" ]]; then pgid=""; fi
    TEST_PGIDS+=("$pgid")
    start=$SECONDS
    local rest state
    while kill -0 "$pid" 2>/dev/null; do
        # A reaped-or-zombie child must end the wait loop even if bash has not printed a status yet.
        rest=$(sed 's/^.*) //' "/proc/$pid/stat" 2>/dev/null || true)
        if [[ -z $rest ]]; then break; fi
        state=$(printf '%s\n' "$rest" | awk '{print $1}')
        if [[ $state == Z ]]; then break; fi
        elapsed=$(( SECONDS - start ))
        if (( elapsed >= TEST_TIMEOUT )); then
            timed_out=1
            break
        fi
        sleep 0.2
    done
    if (( timed_out )); then
        say "TIMEOUT after ${TEST_TIMEOUT}s: $name (pgid=${pgid:-none})"
        if [[ -n $pgid ]]; then
            kill_group "$pgid" TERM
            wait_group_gone "$pgid" || true
            if [[ -n $(group_members "$pgid") ]]; then kill_group "$pgid" KILL; wait_group_gone "$pgid" || true; fi
        fi
        kill -TERM "$pid" 2>/dev/null || true
        sleep 0.5
        kill -KILL "$pid" 2>/dev/null || true
        wait "$pid" 2>/dev/null || true
        tail -n 80 -- "$log" >&2 || true
        return 124
    fi
    set +e
    wait "$pid"
    rc=$?
    set -e
    if [[ -n $pgid && -n $(group_members "$pgid") ]]; then
        say "leftover processes in group $pgid after $name; terminating"
        kill_group "$pgid" TERM
        wait_group_gone "$pgid" || { kill_group "$pgid" KILL; wait_group_gone "$pgid" || true; }
    fi
    if (( rc != 0 )); then
        say "FAIL $name rc=$rc (log: $log)"
        tail -n 100 -- "$log" >&2 || true
        return "$rc"
    fi
    if [[ $name == BtrfsScale ]]; then cat -- "$log"; fi
    say "PASS $name"
}

detect_projects
(( ${#PROJECTS_TO_RUN[@]} > 0 )) || die_env "no test projects selected"
for project in "${PROJECTS_TO_RUN[@]}"; do
    if ! run_project "$project"; then
        die_tests "test project failed: $project"
    fi
    cur_entry=$(mount_entry "$MNT")
    cur_mid=""
    [[ -n $cur_entry ]] && IFS=$'\t' read -r cur_mid _ _ _ <<<"$cur_entry"
    [[ -n $cur_entry && $cur_mid == "$MOUNT_ID" ]] || die_safety "our mount vanished after $project"
done
say "tests complete: ${PROJECTS_TO_RUN[*]}"
exit 0