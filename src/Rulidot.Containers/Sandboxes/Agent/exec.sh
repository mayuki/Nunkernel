# Runs a container's process in its root, as the container's user, with exactly its environment: what the agent's
# init (for the main process) and exec (for the others) run with the container's busybox.
#
#   exec.sh WORKDIR USER N ENV1..ENVN -- COMMAND ARGS...
#
# USER is Docker's: NAME, UID, NAME:GROUP or UID:GID, looked up in the container's /etc/passwd and /etc/group (empty:
# root); the process has no supplementary groups (Docker gives it those /etc/group lists the user in). HOME is the
# user's home unless the environment has one. The command is looked up in the environment's PATH. On a terminal (the
# host asked for one), the process leads a session of its own with the terminal as its controlling one, so that the
# terminal's signals (Ctrl-C) and hangup are its, not the agent's.
bb=/dev/.kw/busybox
w=${1:-/} u=$2 n=$3
shift 3

# The environment: the next N arguments, moved behind the command
home= path=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin
i=0
while [ $i -lt "$n" ]; do
	case $1 in
	HOME=*) home=set ;;
	PATH=*) path=${1#PATH=} ;;
	esac
	set -- "$@" "$1"
	shift
	i=$((i + 1))
done
[ "$1" = -- ] && shift

# The user
files=
[ -r /etc/passwd ] && files=/etc/passwd
[ -r /etc/group ] && files="$files /etc/group"
[ -n "$files" ] || files=/dev/null
spec=${u:-0}
r=$($bb awk -F: -v spec="$spec" '
	BEGIN { n = spec; g = ""; i = index(spec, ":"); if (i) { n = substr(spec, 1, i - 1); g = substr(spec, i + 1) } }
	FILENAME ~ /passwd$/ { if (uid == "" && ($1 == n || (n ~ /^[0-9]+$/ && $3 == n))) { uid = $3; gid = $4; home = $6; name = $1 } next }
	FILENAME ~ /group$/ { if (g != "" && gg == "" && ($1 == g || (g ~ /^[0-9]+$/ && $3 == g))) gg = $3; next }
	END {
		if (uid == "") {
			if (n !~ /^[0-9]+$/) { print "unable to find user " n ": no matching entries in passwd file"; exit 1 }
			uid = n; gid = 0; home = "/"
		}
		if (g != "") {
			if (gg == "") {
				if (g !~ /^[0-9]+$/) { print "unable to find group " g ": no matching entries in group file"; exit 1 }
				gg = g
			}
			gid = gg
		}
		if (home == "") home = "/"
		print uid, gid, (name == "" ? "-" : name), home
	}' $files) || { echo "$r" >&2; exit 126; }
read -r uid gid name uhome <<EOT
$r
EOT

# The working directory (made if missing, as Docker makes it)
[ -d "$w" ] || $bb mkdir -p "$w" 2>/dev/null
cd "$w" || { echo "chdir to cwd (\"$w\") failed: no such directory" >&2; exit 126; }

# The command, by its path (busybox would run its own applets for some names)
cmd=$1
shift
case $cmd in
*/*) ;;
"") echo "no command specified" >&2; exit 126 ;;
*)
	found=
	set -f
	IFS=:
	for d in $path; do
		[ -n "$d" ] || d=.
		if [ -f "$d/$cmd" ] && [ -x "$d/$cmd" ]; then found=$d/$cmd; break; fi
	done
	unset IFS
	set +f
	[ -n "$found" ] || { echo "exec: \"$cmd\": executable file not found in \$PATH" >&2; exit 127; }
	cmd=$found
	;;
esac

# env -i ENV... [HOME=...] [nsenter -S -G ...] COMMAND ARGS: the arguments are ARGS ENV...; put the program before
# ARGS, HOME after the environment, then turn the environment to the front. busybox's nsenter sets the uid and gid
# (and clears the supplementary groups) without entering a namespace; -F keeps it from forking, so the main process
# stays PID 1.
if [ -n "$u" ]; then
	set -- $bb nsenter -F -S "$uid" -G "$gid" -- "$cmd" "$@"
else
	set -- "$cmd" "$@"
fi
if [ -z "$home" ]; then
	set -- "$@" "HOME=$uhome"
	n=$((n + 1))
fi
i=$(($# - n))
while [ $i -gt 0 ]; do
	set -- "$@" "$1"
	shift
	i=$((i - 1))
done
# setsid -c: a new session (this process leads no process group, so it does not fork), the terminal taken from the
# agent's session
[ -t 0 ] && exec $bb setsid -c $bb env -i "$@"
exec $bb env -i "$@"
