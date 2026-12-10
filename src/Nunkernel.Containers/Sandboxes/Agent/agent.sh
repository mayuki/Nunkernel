#!/bin/busybox sh
# Nunkernel's container agent: what the host runs over kwtty, as root on the base initramfs, to make and run a
# container in this machine (docs/containers.md, The guest agent). /data is the container's disk; the root, at
# /data/rootfs, is the image's layers (erofs images on a disk of their own) under an overlay whose upper directory is
# /data/upper, or (for containers made before, and layers that could not be made erofs images) unpacked there.
#
#   agent setup HOSTNAME [ADDR]   hosts, hostname and resolv.conf for the container (extra hosts lines on stdin); ADDR,
#                                 its address on its network, is its hostname's (and the machine's, on lo)
#   agent ready IMAGE-ID          exits 0 when the root is unpacked from that image, 4 when it is the image's layers
#   agent layers DEV OFFSET...    mounts the layers (erofs images on DEV at those offsets, the lowest first) and the
#                                 overlay on them at the root
#   agent whiteouts               "d PATH" removes PATH, "o DIR" empties DIR, "r PATH" removes a whiteout file (stdin)
#   agent unpack                  unpacks a layer's tar from stdin over the root
#   agent mark IMAGE-ID           records that the root is unpacked from that image
#   agent volume DEV N FRESH      mounts a volume's disk on $K/vol/N (FRESH=1: a new one, emptied and marked for copy-up)
#   agent mounts                  the container's mounts, from stdin: TYPE<tab>SOURCE<tab>TARGET<tab>OPTIONS lines
#   agent extract PATH            extracts a tar from stdin into the root's PATH, made if missing (the container not running)
#   agent archive PATH            a tar of the root's PATH on stdout, exit 3 if there is none (the container not running)
#   agent stat PATH               "SIZE MODE-HEX MTIME" of the root's PATH, then its link target (the container not running)
#   agent start HOSTNAME EXEC...  the container's main process: new namespaces, then init
#   agent init HOSTNAME EXEC...   (in the new namespaces) mounts, moves the root onto /, runs exec.sh in it
#   agent exec PID EXEC...        a process in the namespaces and root of the container whose init is PID
#   agent init-pid PID            waits for the container's init (the start process PID's child) to be in its root: its PID
#   agent signal SIGNAL PID       sends a signal
#
# EXEC is what exec.sh takes: WORKDIR USER N ENV1..ENVN -- COMMAND ARGS...
bb=/bin/busybox
R=/data/rootfs
K=/run/kw-ctr

case $1 in
setup)
	$bb mkdir -p $K "$R"
	echo "$2" > $K/hostname
	a=${3:-10.0.2.15}
	[ -n "$3" ] && { $bb ip addr add "$3/32" dev lo 2>/dev/null || true; }
	printf '127.0.0.1\tlocalhost\n::1\tlocalhost ip6-localhost ip6-loopback\n%s\t%s\n' "$a" "$2" > $K/hosts
	$bb cat >> $K/hosts
	echo "nameserver 10.0.2.3" > $K/resolv.conf
	;;
ready)
	[ -f /data/kw-image ] && [ "$($bb cat /data/kw-image)" = "$2" ] && exit 0
	[ -f /data/kw-layers ] && exit 4
	exit 1
	;;
layers)
	dev=$2
	shift 2
	i=0
	lower=
	for off in "$@"; do
		loop=$($bb losetup -f) && $bb losetup -r -o "$off" "$loop" "$dev" || { echo "no loop device for layer $i" >&2; exit 1; }
		$bb mkdir -p $K/l/$i
		$bb mount -t erofs -o ro "$loop" $K/l/$i || { echo "cannot mount layer $i" >&2; exit 1; }
		lower=$K/l/$i${lower:+:$lower}
		i=$((i + 1))
	done
	$bb mkdir -p /data/upper /data/work "$R"
	$bb mount -t overlay -o "lowerdir=$lower,upperdir=/data/upper,workdir=/data/work,index=off" overlay "$R" || exit 1
	[ -f /data/kw-layers ] || { echo "$i" > /data/kw-layers && $bb sync; }
	;;
whiteouts)
	cd "$R" || exit 1
	while IFS= read -r line; do
		p=./${line#? }
		case $line in
		"d "* | "r "*) $bb rm -rf -- "$p" ;;
		"o "*)
			if [ -d "$p" ] && [ ! -L "$p" ]; then
				for f in "$p"/* "$p"/.[!.]* "$p"/..?*; do
					if [ -e "$f" ] || [ -L "$f" ]; then $bb rm -rf -- "$f"; fi
				done
			fi
			;;
		esac
	done
	;;
unpack)
	$bb mkdir -p "$R" && exec $bb tar -x -f - -C "$R"
	;;
mark)
	$bb rm -f /data/kw-image && $bb sync && echo "$2" > /data/kw-image && $bb sync
	;;
volume)
	v=$K/vol/$3
	$bb mkdir -p "$v"
	$bb mount -t ext4 -o noatime "$2" "$v" || exit 1
	/usr/bin/kwbox growfs "$2" "$v" > /dev/null 2>&1
	if [ "$4" = 1 ]; then
		for f in "$v"/* "$v"/.[!.]* "$v"/..?*; do
			if [ -e "$f" ] || [ -L "$f" ]; then $bb rm -rf -- "$f"; fi
		done
		: > "$v/.kw-fresh"
	fi
	;;
mounts)
	$bb mkdir -p $K && $bb cat > $K/mounts
	;;
extract)
	$bb mkdir -p "$R$2" || exit 1
	exec $bb tar -x -f - -C "$R$2"
	;;
archive)
	p=${2%/}
	[ -n "$p" ] || p=/
	[ -e "$R$p" ] || [ -L "$R$p" ] || exit 3
	if [ "$p" = / ]; then cd "$R" && exec $bb tar -c -f - .; fi
	cd "$R${p%/*}/" && exec $bb tar -c -f - "${p##*/}"
	;;
stat)
	[ -e "$R$2" ] || [ -L "$R$2" ] || exit 1
	$bb stat -c '%s %f %Y' -- "$R$2" && { $bb readlink -- "$R$2" || true; }
	;;
start)
	shift
	exec $bb unshare -m -u -i -p -f $bb sh $K/agent init "$@"
	;;
init)
	h=$2
	shift 2
	$bb mount --make-rprivate /
	$bb hostname "$h"
	cd "$R" || exit 125
	for d in proc sys dev tmp etc; do [ -d "$d" ] || $bb mkdir -p "$d"; done
	$bb mount -t proc -o nosuid,nodev,noexec proc proc
	$bb mount -t sysfs -o ro,nosuid,nodev,noexec sysfs sys
	$bb mount -t tmpfs -o nosuid,mode=755,size=65536k tmpfs dev
	$bb mknod -m 666 dev/null c 1 3
	$bb mknod -m 666 dev/zero c 1 5
	$bb mknod -m 666 dev/full c 1 7
	$bb mknod -m 666 dev/random c 1 8
	$bb mknod -m 666 dev/urandom c 1 9
	$bb mknod -m 666 dev/tty c 5 0
	$bb mkdir -p dev/pts dev/shm dev/mqueue
	# The machine's devpts (gid=5,mode=620,ptmxmode=666, as Docker mounts it): the machine is the container's, and the
	# terminals kwtty makes for the container's processes are there, so that ttyname() finds them
	$bb mount --bind /dev/pts dev/pts 2>/dev/null || $bb mount -t devpts -o newinstance,ptmxmode=0666,mode=620,gid=5,nosuid,noexec devpts dev/pts 2>/dev/null
	$bb ln -s pts/ptmx dev/ptmx
	$bb mount -t tmpfs -o nosuid,nodev,noexec,mode=1777,size=65536k shm dev/shm
	$bb mount -t mqueue -o nosuid,nodev,noexec mqueue dev/mqueue 2>/dev/null
	$bb ln -s /proc/self/fd dev/fd
	$bb ln -s /proc/self/fd/0 dev/stdin
	$bb ln -s /proc/self/fd/1 dev/stdout
	$bb ln -s /proc/self/fd/2 dev/stderr
	# The busybox the agent runs in the container's root (it is static), and the script it runs there
	$bb mkdir -p dev/.kw
	$bb cp $bb dev/.kw/busybox
	$bb cp $K/exec.sh dev/.kw/exec.sh
	for f in hosts hostname resolv.conf; do
		[ -L etc/$f ] && $bb rm -f etc/$f
		[ -e etc/$f ] || : > etc/$f
		$bb mount --bind $K/$f etc/$f
	done
	# The container's mounts: tmpfs; host directories (over 9p in $K/bind) and volumes (their disks in $K/vol), bound in.
	# A new volume first gets what the image has at its path (Docker's copy-up).
	if [ -f $K/mounts ]; then
		while IFS='	' read -r type src dst opts; do
			t=.$dst
			case $type in
			tmpfs)
				$bb mkdir -p "$t" && $bb mount -t tmpfs -o "$opts" tmpfs "$t" || { echo "cannot mount a tmpfs on $dst" >&2; exit 125; }
				;;
			bind | volume)
				if [ -d "$src" ]; then
					$bb mkdir -p "$t"
				else
					$bb mkdir -p "${t%/*}"
					[ -e "$t" ] || : > "$t"
				fi
				if [ "$type" = volume ] && [ -e "$src/.kw-fresh" ]; then
					$bb rm -f "$src/.kw-fresh"
					if [ -d "$t" ]; then
						$bb cp -a "$t/." "$src/" 2> /dev/null
						$bb chown "$($bb stat -c %u:%g "$t")" "$src" && $bb chmod "$($bb stat -c %a "$t")" "$src"
					fi
				fi
				$bb mount --bind "$src" "$t" || { echo "cannot mount $dst" >&2; exit 125; }
				case ",$opts," in *,ro,*) $bb mount -o remount,bind,ro "$t" ;; esac
				;;
			esac
		done < $K/mounts
	fi
	ulimit -n 1048576 2>/dev/null || ulimit -n 524288 2>/dev/null
	$bb mount --rbind "$R" "$R"
	cd "$R" && $bb mount --move . / || exit 125
	exec $bb chroot . /dev/.kw/busybox sh /dev/.kw/exec.sh "$@"
	;;
exec)
	pid=$2
	shift 2
	cd / && exec $bb nsenter -t "$pid" -m -u -i -p -r -- /dev/.kw/busybox sh /dev/.kw/exec.sh "$@"
	;;
init-pid)
	# The start process's child (unshare forks it into the new PID namespace), once its root is the container's: the
	# root's /dev/.kw is there only after init's chroot. Fails if the start process ends first.
	while [ -d /proc/$2 ]; do
		for c in $($bb cat /proc/$2/task/$2/children 2>/dev/null); do
			[ -e /proc/$c/root/dev/.kw/exec.sh ] && { echo "$c"; exit 0; }
		done
		$bb usleep 5000
	done
	exit 1
	;;
signal)
	exec $bb kill -s "$2" "$3"
	;;
*)
	echo "agent: unknown command $1" >&2
	exit 2
	;;
esac
