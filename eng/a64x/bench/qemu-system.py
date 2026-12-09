#!/usr/bin/env python3
# Runs the benchmarks under qemu-system-aarch64 (TCG, one vCPU, one TCG thread): boots Debian's arm64 "nocloud" image
# and works in a chroot of the Debian root that Nunkernel's guest uses.
#   qemu-system.py DIR [CPU]
# DIR holds nocloud.qcow2 (cloud.debian.org, debian-13-nocloud-arm64.qcow2), root.img (ext4 of the unpacked
# debian.erofs: mke2fs -t ext4 -d ROOT root.img) and sdk.img (ext4 of the linux-arm64 SDK with sdk-bench.sh, kb.a64
# and cold.a64 beside it). The disks are opened as snapshots. Environment:
#   VM_CMDS  commands to run in the chroot before the SDK workload, separated by ";;" (e.g. "/sdk/kb.a64;;/sdk/cold.a64 16")
#   ROUNDS   how many times to run /sdk/sdk-bench.sh (default 1; 0 for none)
import os, re, select, subprocess, sys, time

vm = sys.argv[1]
cpu = sys.argv[2] if len(sys.argv) > 2 else "neoverse-n1"
log = open(os.path.join(vm, "console.log"), "wb")
cmd = ["qemu-system-aarch64", "-M", "virt", "-cpu", cpu, "-accel", "tcg,thread=single", "-smp", "1", "-m", "2048",
       "-bios", "/usr/share/qemu-efi-aarch64/QEMU_EFI.fd",
       "-drive", f"if=none,file={vm}/nocloud.qcow2,format=qcow2,id=hd0,snapshot=on", "-device", "virtio-blk-pci,drive=hd0",
       "-drive", f"if=none,file={vm}/root.img,format=raw,id=hd1,snapshot=on", "-device", "virtio-blk-pci,drive=hd1",
       "-drive", f"if=none,file={vm}/sdk.img,format=raw,id=hd2,readonly=on", "-device", "virtio-blk-pci,drive=hd2",
       "-nic", "none", "-nographic", "-no-reboot"]
p = subprocess.Popen(cmd, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
buf = b""


def expect(pattern, timeout):
    global buf
    end = time.time() + timeout
    rx = re.compile(pattern)
    while True:
        m = rx.search(buf)
        if m:
            out, buf = buf[:m.end()], buf[m.end():]
            return out
        left = end - time.time()
        if left <= 0:
            raise TimeoutError(pattern.decode() + " not seen; the console ends: " + buf[-400:].decode(errors="replace"))
        if select.select([p.stdout], [], [], min(left, 5))[0]:
            data = os.read(p.stdout.fileno(), 65536)
            if not data:
                raise EOFError("qemu exited")
            log.write(data)
            log.flush()
            buf += data


def send(text):
    p.stdin.write(text.encode())
    p.stdin.flush()


def run(command, timeout=3600):
    send(command + "; echo __rc=$?\n")
    out = expect(rb"__rc=\d+\r?\n", timeout)
    expect(rb"READY> ", 30)
    return out.decode(errors="replace").replace("\r", "")


# The image's first boot asks for a keymap, a time zone and a root password on the console.
t0 = time.time()
while True:
    seen = expect(rb"login: |Press any key to proceed|[Pp]lease enter[^\n]*: |\(empty to skip\)[^\n]*: ", 900)
    if seen.endswith(b"login: "):
        break
    send("root\n" if b"password" in seen.splitlines()[-1].lower() else "\n")
print(f"boot to login: {time.time() - t0:.1f} s", flush=True)
send("root\n")
if expect(rb"Password: |[#$] ", 120).endswith(b"Password: "):
    send("root\n")
    expect(rb"[#$] ", 120)
send("stty -echo; PS1='READY> '\n")
expect(rb"READY> ", 60)
print(run("uname -r; nproc").strip(), flush=True)
run("mount /dev/vdb /mnt && mkdir -p /mnt/sdk && mount -o ro /dev/vdc /mnt/sdk && mount -t proc proc /mnt/proc"
    " && mount --rbind /dev /mnt/dev && mount -t sysfs sys /mnt/sys && mount -t tmpfs tmpfs /mnt/tmp")
for command in os.environ.get("VM_CMDS", "").split(";;"):
    if command.strip():
        print(command.strip() + "\n" + run("chroot /mnt " + command.strip()), flush=True)
for _ in range(int(os.environ.get("ROUNDS", "1"))):
    out = run("chroot /mnt /bin/sh /sdk/sdk-bench.sh /sdk /tmp/w")
    print("\n".join(line for line in out.splitlines() if line.startswith("@@") or "rror" in line), flush=True)
send("poweroff -f\n")
try:
    p.wait(60)
except Exception:
    p.kill()
