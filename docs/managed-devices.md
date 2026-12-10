# Managed devices: character devices served by C#

This document is the design for character devices that the host adds to the guest and serves in C#: the host says
"`mydevice0`", a node `/dev/mydevice0` appears in the guest, and every `open`, `read`, `write`, `ioctl`, `poll` and
`close` a guest program makes on it is answered by a C# object of the host. The first of the
[milestones](#milestones) is built: the guest's driver (in the kernel Nunkernel carries, `kernel/patches/0007-*`),
the host's device model and the public API, with the helpers of the second; the later ones are not.

## In short

- **A virtio device of our own on kwvirtio, with a driver of its own in the guest kernel.** kwvirtio is the
  transport the graphics card already uses: any virtio device the host offers is bound by the kernel's driver for
  that device ID. A new driver, `rlcdev` (`drivers/char/rlcdev.c`, about 1,100 lines), binds to a new device type,
  creates a character device for each node the host announces, and forwards the file operations to the host as
  requests on a virtqueue. No new host import, no guest program, no change to kwvirtio.
- **The node is the kernel's own.** The driver adds it as a device of a class `rlcdev`, so devtmpfs
  (which the guest's `/dev` is) makes `/dev/NAME` at once, with the mode, owner and group the host gave. It is a
  real character device (a major number of its own, `/sys/class/rlcdev/NAME`): `open(2)`, `read(2)`,
  `write(2)`, `ioctl(2)`, `poll(2)`, `select(2)`, `epoll(7)`, `O_NONBLOCK`, `SIGIO`, `lseek(2)` where the host
  says so, and in a later milestone `mmap(2)` of memory the host reads in place.
- **Readiness belongs to the host.** Each open file has a readiness mask (`EPOLLIN`, `EPOLLOUT`, ...) that the host
  sets whenever it changes and the driver keeps; `poll` answers from it without asking the host, and a change
  wakes the waiters. A blocking `read` is a request that the host answers when it has data; a signal cancels it.
- **The C# side is an async object model.** A `ManagedDevice` opens `ManagedDeviceFile`s, whose `ReadAsync`,
  `WriteAsync`, `IoctlAsync`, `FlushAsync` and `DisposeAsync` are the file's operations; a guest signal is the
  `CancellationToken`, an errno is a `DeviceException`. Nodes are given at boot (`LinuxMachineOptions`) or added
  and removed while the machine runs (`LinuxMachine.ManagedDevices`). Helpers cover the common shapes: a byte
  pipe in both directions (`System.IO.Pipelines`), `ioctl` commands with `_IOR`/`_IOW` encodings computed from a C#
  struct.
- **What it costs.** A kernel patch (unkernel's Linux series, so `eng/build-kernel.sh` and the saved CIL again),
  a device model of a few hundred lines on the host, and a round trip through the virtqueue for each operation.
  Without the new kernel the host offers the device and nothing binds it: `ManagedDevices.Ready` says so instead of
  hanging.

## What it looks like

On the host:

```csharp
using System.Runtime.InteropServices;
using System.Text;
using Nunkernel;
using Nunkernel.Devices;

await using var machine = LinuxMachine.Create(new LinuxMachineOptions
{
    DistroImage = await DistroImages.FetchAsync("alpine"),
    ManagedDevices = new ManagedDevicesOptions
    {
        // There before the guest's init runs
        Devices = [new ManagedDeviceDefinition("sensor0", new SensorDevice())],
    },
});
await machine.StartAsync();

// Added while the guest runs: /dev/upper0 exists once AddAsync returns
await using var upper = await machine.ManagedDevices!.AddAsync("upper0", ManagedDevice.FromPipe(async (pipe, ct) =>
{
    // One call per open file: what the guest writes comes in on pipe.Input, what it reads goes out on pipe.Output
    while (true)
    {
        var read = await pipe.Input.ReadAsync(ct);
        foreach (var segment in read.Buffer)
            await pipe.Output.WriteAsync(Encoding.ASCII.GetBytes(Encoding.ASCII.GetString(segment.Span).ToUpperInvariant()), ct);
        pipe.Input.AdvanceTo(read.Buffer.End);
        if (read.IsCompleted) break;
    }
}));

// One open file (descriptor 3) for both directions: each open(2) gets a pipe of its own
var result = await machine.ExecuteAsync("sh", ["-c", "exec 3<>/dev/upper0; echo hello >&3; head -c 6 <&3"]);

[StructLayout(LayoutKind.Sequential)]
struct SensorReading
{
    public long TimestampNs;
    public int MilliCelsius;
    public int Flags;
}

sealed class SensorDevice : ManagedDevice
{
    public static readonly IoctlCommand GetReading = IoctlCommand.Read<SensorReading>('S', 1);
    public static readonly IoctlCommand SetIntervalMs = IoctlCommand.Write<int>('S', 2);

    public override ValueTask<ManagedDeviceFile> OpenAsync(DeviceOpenContext context, CancellationToken cancellationToken)
        => ValueTask.FromResult<ManagedDeviceFile>(new SensorFile());

    sealed class SensorFile : ManagedDeviceFile
    {
        private int _intervalMs = 1000;

        public override ValueTask<long> IoctlAsync(DeviceIoctl ioctl, CancellationToken cancellationToken)
        {
            if (ioctl.Command == GetReading)
                ioctl.WriteOutput(new SensorReading { TimestampNs = Environment.TickCount64 * 1_000_000, MilliCelsius = 21_500 });
            else if (ioctl.Command == SetIntervalMs)
                _intervalMs = ioctl.ReadInput<int>();
            else
                return base.IoctlAsync(ioctl, cancellationToken);  // ENOTTY
            return ValueTask.FromResult(0L);
        }
    }
}
```

In the guest, an ordinary program of the guest's architecture (aarch64), which cannot tell the device from one a
kernel driver serves:

```c
struct sensor_reading { int64_t timestamp_ns; int32_t milli_celsius; int32_t flags; };
#define SENSOR_GET_READING _IOR('S', 1, struct sensor_reading)

int fd = open("/dev/sensor0", O_RDWR);
struct sensor_reading r;
ioctl(fd, SENSOR_GET_READING, &r);   /* answered by SensorFile.IoctlAsync on the host */
```

```text
$ ls -l /dev/sensor0 /dev/upper0
crw-rw-rw-    1 root     root      248,   0 Dec 10 12:00 /dev/sensor0
crw-rw-rw-    1 root     root      248,   1 Dec 10 12:00 /dev/upper0
$ cat /sys/class/rlcdev/upper0/dev
248:1
```

## Requirements

1. A node under `/dev` with a name the host chooses, there without anything run in the guest; mode, owner and group
   from the host.
2. The file operations of a character device, answered in C#: open (with who opens), read, write, ioctl, poll,
   close; non-blocking and blocking I/O; a blocking call interrupted by a signal as on any device.
3. Nodes added and removed while the machine runs; a node removed while open behaves as a device that went away
   (`ENODEV`, `POLLHUP`).
4. Async C#, with handlers that may take as long as they like (seconds) without holding a kernel thread.
5. Several nodes, several open files per node, several guest threads in one file at once; SMP kernels.
6. A guest without the driver, or a host without the device, works as before.
7. Later: memory shared with the host (`mmap`), the caller's memory during an `ioctl` (pointers inside the
   argument), snapshots, containers (`docker run --device`).

Not goals: block devices (kwblk is there), network devices (kwnet), ttys (kwserial, below, is the way for
those), and devices whose driver must run in the guest kernel's own context (DMA, interrupts of hardware).

## Options

What the guest kernel already has (`arch/wasm/configs/kw_defconfig` of unkernel's Linux series: no modules,
`FUSE_FS=y`, no `CUSE`, no `VIRTIO_CONSOLE`; drivers kwserial and kwvirtio), and what each way would need:

| | Kernel change | Guest program | Node | ioctl | poll | mmap | Hot-plug | Path of an operation |
|---|---|---|---|---|---|---|---|---|
| kwserial (exists) | none | none | `/dev/ttyACM0`–`3` | termios only | yes | no | 4 slots | 8 imports, IRQ 12 |
| virtio-console | `VIRTIO_CONSOLE=y` | a symlink per port | `/dev/vportNpM` | no | yes | no | yes | virtqueue |
| CUSE | `CUSE=y` | a relay `/dev/cuse` ⇄ vsock per device | `/dev/NAME` | yes (with retries) | yes | no | yes | guest kernel → relay process → vsock → host |
| FUSE on a file | none | a relay `/dev/fuse` ⇄ vsock, a mount per device | a regular file | restricted | yes | no | yes | the same |
| A kw driver with imports | a driver | none | `/dev/NAME` | yes | yes | yes | yes | new imports, an IRQ bit |
| **rlcdev on kwvirtio** | **a driver** | **none** | **`/dev/NAME`** | **yes** | **yes** | **yes (M3)** | **yes** | **virtqueue** |

- **kwserial** is upstream's driver for the host's serial ports, and Nunkernel's host answers it `-ENODEV` today.
  Its host side alone would give byte streams on `/dev/ttyACM0`–`3` with no kernel change. They are ttys: a line
  discipline in between (raw mode has to be set by the program), at most four, no ioctl of our own. Worth doing for
  what is a serial port (a C# end of a guest's `/dev/ttyACM0`), but not this.
- **virtio-console** is a stock driver that only needs the configuration (`VIRTIO_CONSOLE=y`), with named ports
  that the host adds and removes and open and close notices. It is a stream: no ioctl, one opener at a time, and
  the nodes are `vportNpM` (udev's rules make `/dev/virtio-ports/NAME`; the guest has no udev).
- **CUSE** has the semantics wanted (`CUSE_INIT` names the node, unrestricted ioctl with retries for pointers, poll
  notifications) and a documented protocol (FUSE's). It is not in the kernel either, so it needs a rebuild as much
  as a driver of our own does, and on top of that a process in the guest per device that copies requests between
  `/dev/cuse` and a vsock socket: a program to ship and start (kwbox has none), every operation two more trips
  through kwemu (the relay's read and write), and a device that dies with its relay (OOM killer, `kill -9`, a
  container's PID namespace). FUSE on a file (mounted with `rootmode=0100666`) is in the kernel, but has the same
  relay, regular files for nodes and only restricted ioctls.
- **A kw driver with imports of its own** (as kwshm) would do, but needs new imports (`wasm_driver_cdev_*`) in every
  host of the kernel, an IRQ bit and SMP plumbing that kwvirtio already has (calls from other CPUs sent to CPU 0,
  answers kept until the kernel's interrupt), and its host side would repeat `VirtioHost`.
- **rlcdev on kwvirtio** is chosen: the transport, its SMP handling and its host side exist; the kernel's import
  list and `KW_ABI_VERSION` do not change; old hosts offer no such device and old kernels bind none. Upstream's
  JavaScript host could serve the same device. The cost is the driver.

The C# API below does not depend on the transport: a CUSE back end could serve the same `ManagedDevice` objects if
that were ever wanted.

## Architecture

```text
guest program            open("/dev/sensor0") read() write() ioctl() poll() close()
                                        │
guest kernel   rlcdev (drivers/char/rlcdev.c): a cdev per node, the class rlcdev, devtmpfs nodes
                 file ops → requests (requestq), cancels (cancelq); events (eventq) → nodes, readiness
                                        │ virtio split rings in kernel memory
               kwvirtio (exists): wasm_driver_virtio_* imports, WASM_IRQ_VIRTIO
═══════════════════════════════════════════════════════════════════════════════════ kernel ⇅ host
Nunkernel.Host VirtioHost (exists) → ManagedDeviceTransport : IVirtioDevice (new)
                 pops chains on CPU 0's thread, dispatches each request, completes it from any thread,
                 keeps the nodes, the open files, the requests in flight and the events to send
                                        │
Nunkernel      ManagedDevice / ManagedDeviceFile (the application's), LinuxMachine.ManagedDevices
```

## The guest's driver (rlcdev)

A virtio driver, built in (`CONFIG_RLCDEV=y`, depends on `KWVIRTIO`), in a patch of its own to unkernel's Linux
series with its UAPI header `include/uapi/linux/virtio_rlcdev.h` (the [wire protocol](#wire-protocol) below). It
binds to the device ID `VIRTIO_ID_RLCDEV`; kwvirtio matches drivers by device ID alone (`id.vendor` is
`VIRTIO_DEV_ANY_ID`). Its name has no `kw`: that prefix is unkernel's, for its own drivers (kwvirtio, kwtty,
kwshm, ...), and this driver is Nunkernel's.

### Device, features, queues and configuration

- **Device ID** `0x524c0001` (`"RL"` and a number): a private ID far above the range the virtio specification
  assigns (below 64 so far), so that no stock driver claims it. The device is Nunkernel's own and is not proposed
  to OASIS or to unkernel, so the ID stays private.
- **Queues**: 0 `requestq` (requests and room for their answers, 256 entries), 1 `eventq` (empty buffers the host
  fills with events, 64 entries), 2 `cancelq` (cancellations, 16 entries: a queue of their own, so that a full
  request queue cannot hold one up, as virtio-fs's hiprio queue).
- **Features**: `VIRTIO_F_VERSION_1` (kwvirtio's), and two of the device's own, for later milestones:
  `RLCDEV_F_MMAP` (bit 0, shared regions) and `RLCDEV_F_CALLER_MEMORY` (bit 1, the caller's memory during a
  request). A driver that does not know one does not accept it, and the host then does not use it.
- **Configuration space** (read once at probe): `max_nodes` (the minors the driver reserves, 1–256),
  `max_io` (the largest payload of one read or write request), `max_ioctl` (the largest argument copied in or out,
  at most `_IOC_SIZEMASK` = 16,383), `event_size` (the bytes of each event buffer).

Probe: `alloc_chrdev_region()` for `max_nodes` minors under the name `rlcdev` (in `/proc/devices`; the class
`rlcdev` is registered once, at init), the three queues, the event buffers made available, `virtio_device_ready()`.
The host announces its nodes when the event queue is first notified, filling the buffers it has during the kick
(kwvirtio: an answer given inside the notify import is in the used ring when the import returns; on an SMP kernel
probe notifies through `kw_host_call()`, so on CPU 0). Probe then takes the events and applies them, and does it again
until a round brings no node event (64 buffers, and up to 256 nodes): **the nodes the host gave at boot exist before
the kernel runs init.**

### Nodes

An event `NODE_ADD` names a node: the host's id for it, its name, mode, owner, group, whether it is seekable and its
size. Node events are taken in the event queue's callback and handled by a work item, since creating a device
sleeps (the probe waits for it, with `flush_work()`). The node is a `struct device` of the class with a `struct
cdev` beside it, added together (`cdev_device_add()`) on a free minor, with a `struct device_type` whose `devnode()`
gives devtmpfs the mode, owner and group (the class's `devnode()` has no owner or group). devtmpfs makes the node
before `device_add()` returns, so the driver then sends `NODE_STATUS` (the result and the device number) back on the
request queue, and the host's `AddAsync` completes: when it returns, `/dev/NAME` is there. A name is one or more
segments of `[A-Za-z0-9._-]` joined by `/` (devtmpfs makes the directories: `managed/sensor0` is
`/dev/managed/sensor0`; in sysfs, where a name has no `/`, it is `/sys/class/rlcdev/managed!sensor0`), at most 63
bytes, with no `.` or `..` segment; the driver refuses one that another node of its own has (`EEXIST`) or that is
malformed (`EINVAL`), and the host refuses those before it sends anything. The driver also refuses a name that the
guest's `/dev` has already: `EEXIST` for another device's node (`null`) or a directory (`managed` once
`managed/sensor0` exists), `ENOTDIR` where a directory of the name is a node (`null/x`). `device_add()` ignores
what devtmpfs answers, so the driver looks the name up in devtmpfs itself (through a mount of its own): before it
adds the device, so that no uevent names what `/dev` has, and after, to see that the entry is the node's.

`NODE_REMOVE` takes the node away (`cdev_device_del()`): the name disappears from `/dev` (and the directories
devtmpfs made for it, once empty). Open files of the node stay open and become dead (below); they keep the node's
memory, its `struct cdev` included, so its minor is free again at once.

No guest program is involved: no udev or mdev (the guest has neither), and the base's `rc` and kwhotplug, which set
the modes of other drivers' nodes, have nothing to do.

### File operations

| Operation | The driver | Request |
|---|---|---|
| `open` | picks the file's handle; `stream_open()` for a stream node (no position: `lseek`, `pread` and `pwrite` fail with `ESPIPE`); sends OPEN with the caller's tgid, tid, fsuid, fsgid, comm and the flags | OPEN (the handle) → the file's initial readiness |
| `release` (the last close) | sends RELEASE and does not wait | RELEASE |
| `flush` (every `close` of a descriptor) | only when the host asked for it at OPEN | FLUSH |
| `read` | at most `max_io` per request (a short read is a read); copies to the caller | READ (offset, length) → bytes |
| `write` | at most `max_io` per request (a short write is a write); copies from the caller | WRITE (offset, bytes) → count |
| `unlocked_ioctl`, `compat_ioctl` | copies the argument in and out by the command's encoding (below) | IOCTL (command, argument, input) → value, output |
| `poll` | `poll_wait()` on the file's queue, returns the mask it keeps; no request | — |
| `fasync` | `fasync_helper()`; `kill_fasync()` when the mask gains `EPOLLIN`, `EPOLLOUT` or `EPOLLHUP` | — |
| `llseek` | stream: `-ESPIPE`; seekable: `fixed_size_llseek()` with the node's size (`SEEK_END` is relative to it) | — |
| `fsync` | | FSYNC (whether data only) |
| `mmap` (M3) | maps the node's shared region | — |

The flags a request carries are the file's at the time (`O_NONBLOCK` can change with `fcntl`), so the host knows
whether the caller may wait.

### Requests, blocking and signals

A request is one descriptor chain: the request header and its payload (readable by the host), then the answer
header and room for its payload (writable). The driver allocates both with the request, puts them in the request
queue under the queue's lock, kicks, and waits on the request's completion with
`wait_for_completion_interruptible()`. When the queue is full it waits for room (`wait_event_interruptible()`;
nothing was sent, so a signal there just restarts the call). RELEASE and NODE_STATUS, which nobody waits for, wait
for room in a list of the driver's instead, sent in order as answers free entries.

The host may answer at once or much later: a blocking `read` of a device with no data is a request the host holds
until it has some. **A signal** (the waiter wakes with `-ERESTARTSYS`) makes the driver send CANCEL with the
request's id on the cancel queue and wait again, killably, for the answer, which the host must then give soon: the
handler's `CancellationToken` is cancelled, and a handler that throws `OperationCanceledException` is answered
`-EINTR`. For a request it cancelled, the driver returns `-ERESTARTSYS` when the answer is `-EINTR` (so
`SA_RESTART` restarts the call, as on any device; without a pending signal an `-EINTR` stays `-EINTR`), and
whatever the host did for anything else: data that came with the answer is not lost. `SIGKILL` while waiting for a
cancelled request abandons it: the driver frees the request when the host's answer comes, whenever that is (an
OPEN that the host completes after it is released at once). No request waits forever on a host that has gone (see
[Removal](#removal-and-hang-up)).

An answer given inside the notify import (a handler that completes synchronously, below) is in the used ring when
the kick returns: the driver takes the answers there before it sleeps, so such a request costs no sleep. That holds on the UP kernel and on CPU 0 of an SMP one; another CPU's kick reaches the host through CPU 0's
interrupt, and its answer comes with the next one.

### Readiness: poll, select, epoll and SIGIO

Each open file keeps a readiness mask (`EPOLLIN`, `EPOLLOUT`, `EPOLLPRI`, `EPOLLERR`, `EPOLLHUP`, `EPOLLRDHUP`; the
driver adds `EPOLLRDNORM`/`EPOLLWRNORM` to `EPOLLIN`/`EPOLLOUT`) with a sequence number. The host sets it in the
answer to OPEN, may set it in any answer, a failed one's included (the answer to a READ that took the last bytes, or
to one that found none and fails with `EAGAIN`, clears `EPOLLIN` in the same message), and sends `READY` events
whenever it changes otherwise. The driver takes an answer's mask whether the call succeeded or not: the host sends no
`READY` event for a change that an answer carried. It takes a mask only when its sequence number is newer than the one
it has (serial number arithmetic: 32 bits that wrap), since answers and events come on different queues and can pass
each other; a newer mask wakes the file's wait queue (poll, select and epoll) and, when it gains `EPOLLIN`, `EPOLLOUT`
or `EPOLLHUP`, sends `SIGIO` to the file's owner.

The driver, not the host, picks each open file's handle (an `xarray` that allocates them cyclically from 1, so a
handle comes back only after the other 2³² − 1 have been used), and OPEN carries it: a `READY` event the host sends
just after its answer to OPEN names a file the driver knows, even when the event is taken before the answer. A
handle is free again when the host has answered the file's RELEASE.

So `poll` never asks the host and never sleeps in the driver, and no wake-up is lost: the host sends every change,
and the latest wins. A device that does not manage readiness leaves the default, readable and writable, so that a
program that polls before a blocking read still works (the read then waits in the host).

### Reads and writes

Payloads go through a bounce buffer of the driver, one `kmalloc()` of the request's size (at most `max_io`; when
memory is short, halved down to a page, which makes a short read or write). A chain is at most four descriptors
(the header, the payload, the answer's header, its payload): with no indirect descriptors (kwvirtio's host refuses
them) 64 requests fit in the 256 entries. A later step, measured before it is taken: the caller's pages pinned
(`pin_user_pages_fast()`) as the payload's descriptors instead of a bounce buffer (the guest's user memory is in the
linear memory too, so the host would read and write it in place).

The offset is passed for seekable nodes and is the file's position; the driver advances it by what the host
answers. For stream nodes it is 0.

### ioctl

The command's encoding (`_IOC_DIR`, `_IOC_SIZE`; the guest is arm64, so the generic layout: 8 bits number, 8 bits
type, 14 bits size, 2 bits direction) says what to copy:

| Direction | Before the request | After the answer |
|---|---|---|
| `_IOC_NONE` | nothing: the argument is a value | nothing |
| `_IOC_WRITE` | `_IOC_SIZE` bytes from the argument | nothing |
| `_IOC_READ` | nothing | `_IOC_SIZE` bytes to the argument |
| `_IOC_READ \| _IOC_WRITE` | `_IOC_SIZE` bytes from the argument | `_IOC_SIZE` bytes to the argument |

A size above `max_ioctl` is `-ENOTTY` in the driver, a fault in a copy `-EFAULT`. The host's answer gives the value
the syscall returns (≥ 0) or an errno. Commands that are not encoded this way (old ones that pass a pointer with
direction and size 0) get their argument as a value; the host cannot follow such a pointer, nor one inside a
structure, until **caller memory** (M3, `RLCDEV_F_CALLER_MEMORY`): during a request the host may send an event
`CALLER_COPY` (the request's id, an address of the caller's, a length and a direction); the driver's thread that
waits for that request wakes, does the `copy_from_user()` or `copy_to_user()` in the caller's own context, and sends
the bytes (or the fault) back as a request `CALLER_DATA`, then waits again. That is CUSE's ioctl retry, made a
general facility of any request.

### Removal and hang-up

A node removed while open, or a device reset: the driver marks the node dead, sets every open file's mask to
`EPOLLHUP | EPOLLERR` (waking its waiters) and fails every operation but `release` with `-ENODEV`, without asking
the host; requests in flight are answered by the host (`-ENODEV`), and those of a reset device are failed by the
driver itself, since a reset device answers nothing more. A host that wants a hang-up without a removal (a peer
that went away) sets `EPOLLHUP` in the file's mask and answers what it likes.

### SMP and atomic context

Everything the driver does runs in process context except taking answers and events, which run in the queue
callbacks (the kwvirtio interrupt, on CPU 0): an answer completes its request, a `READY` event updates a mask and
wakes (`wake_up()` and `kill_fasync()` are fine there), and node events go to a work item. The queues are protected
by spin locks, the node table by a mutex, the readiness of the files by their table's lock. kwvirtio sends
notifications from other CPUs to CPU 0 itself. Nothing in the driver needs to know it runs on Wasm but the probe's
first notification, made on CPU 0 (`kw_host_call()`) so that the host's answer is there when it returns.

### Restore of a snapshot

Not in milestone 1, which refuses snapshots. For milestone 4, the driver registers a park restore notifier (`kw_park_register_restore_notifier()`, as kwvsock and kwserial do):
after a restore, the host it talks to is a new one, which knows the nodes again (see [Snapshots](#snapshots)) but
none of the open files. Every open file becomes dead as above (`EPOLLHUP`, `-ENODEV`), its RELEASE still sent.

## Wire protocol

All fields little-endian, structures packed as written (natural alignment, no holes).

### Requests

```c
#define VIRTIO_ID_RLCDEV		0x524c0001

#define RLCDEV_F_MMAP			0	/* nodes may have a shared region (M3) */
#define RLCDEV_F_CALLER_MEMORY		1	/* CALLER_COPY events and CALLER_DATA requests (M3) */

struct rlcdev_config {
	__le32 max_nodes;		/* 1..256 */
	__le32 max_io;			/* bytes of one READ or WRITE payload */
	__le32 max_ioctl;		/* bytes of an ioctl argument, <= 16383 */
	__le32 event_size;		/* bytes of each eventq buffer, >= sizeof(struct rlcdev_event) */
};

/* The readable part of a requestq chain: this header, then the op's payload. */
struct rlcdev_req {
	__le64 id;			/* unique among the driver's requests in flight (CANCEL names it) */
	__le32 op;			/* RLCDEV_OP_* */
	__le32 node;			/* the host's id of the node */
	__le64 file;			/* the driver's handle of the open file (OPEN gives it); 0 for NODE_STATUS */
	__le32 pid;			/* the caller's thread group, in the initial PID namespace */
	__le32 f_flags;			/* the file's flags now (O_ACCMODE, O_NONBLOCK, O_APPEND, O_SYNC, ...) */
	__le64 arg0;			/* per op, below */
	__le64 arg1;			/* per op, below */
};					/* 48 bytes */

struct rlcdev_open {			/* OPEN's payload */
	__le32 tid;			/* the opening thread */
	__le32 uid, gid;		/* fsuid and fsgid, in the initial user namespace */
	__le32 reserved;
	char comm[16];			/* NUL-padded */
};
```

### Answers

```c
/* The writable part of a requestq chain: this header, then room for the payload. */
struct rlcdev_resp {
	__le64 id;			/* the request's */
	__le32 error;			/* 0 or -errno (two's complement) */
	__le32 length;			/* payload bytes after this header */
	__le64 value;			/* per op, below */
	__le32 events;			/* the file's readiness (EPOLL* bits) as of this answer ... */
	__le32 events_seq;		/* ... and its sequence number; 0: the answer does not set it */
	__le32 open_flags;		/* OPEN: RLCDEV_FOPEN_* */
	__le32 reserved;
};					/* 40 bytes */

#define RLCDEV_FOPEN_FLUSH		0x1	/* send FLUSH on every close of a descriptor */
```

### Operations

| op | Name | arg0 | arg1 | Payload to the host | Answer: value | Payload back |
|---|---|---|---|---|---|---|
| 1 | `OPEN` | | | `struct rlcdev_open` | the file's handle again | |
| 2 | `RELEASE` | | | | | |
| 3 | `READ` | offset | length (≤ `max_io`) | | bytes read (0: end of file) | the bytes |
| 4 | `WRITE` | offset | length (≤ `max_io`) | the bytes | bytes written | |
| 5 | `IOCTL` | command | argument (as passed) | `_IOC_SIZE` bytes when `_IOC_WRITE` | the syscall's return value (≥ 0) | `_IOC_SIZE` bytes when `_IOC_READ` |
| 6 | `FLUSH` | | | | | |
| 7 | `FSYNC` | 1: data only | | | | |
| 8 | `NODE_STATUS` | the event it answers (`NODE_ADD`, `NODE_REMOVE`) | 0 or -errno (low 32 bits), the device number (`new_encode_dev`, high 32 bits) | | | |
| 9 | `CALLER_DATA` (M3) | the request's id | 0 or -EFAULT | the bytes, for a copy from the caller | | |

The host answers every chain it takes, `RELEASE` and `NODE_STATUS` included (a chain's descriptors are the
driver's until then); errors there are ignored. An unknown op is answered `-ENOSYS`, an OPEN whose handle is 0 or
names a file that is open or opening `-EINVAL`.

### Cancellations

A `cancelq` chain is `{ __le64 id; }` and nothing writable. The host answers it at once and cancels the request,
which it then answers soon; a cancel for a request already answered, or unknown, does nothing.

### Events

```c
/* One per eventq buffer; the driver gives the buffer back to the queue after it. */
struct rlcdev_event {
	__le32 type;			/* RLCDEV_EV_* */
	__le32 node;
	__le64 file;			/* READY */
	__le32 events, events_seq;	/* READY: as in struct rlcdev_resp */
	__le32 mode;			/* NODE_ADD: permission bits (07777) */
	__le32 uid, gid;		/* NODE_ADD: owner and group, in the initial user namespace */
	__le32 flags;			/* NODE_ADD: RLCDEV_NODE_* */
	__le64 size;			/* NODE_ADD, NODE_SIZE: what SEEK_END is relative to */
	__le64 request;			/* CALLER_COPY: the request's id */
	__le64 address;			/* CALLER_COPY: the caller's address */
	__le32 length, direction;	/* CALLER_COPY: bytes; 0 from the caller, 1 to the caller */
	char name[64];			/* NODE_ADD: NUL-terminated, segments of [A-Za-z0-9._-] joined by '/' */
};					/* 136 bytes */

#define RLCDEV_EV_NODE_ADD		1
#define RLCDEV_EV_NODE_REMOVE		2
#define RLCDEV_EV_NODE_SIZE		3
#define RLCDEV_EV_READY			4
#define RLCDEV_EV_CALLER_COPY		5	/* M3; the bytes to the caller follow the event in its buffer */

#define RLCDEV_NODE_SEEKABLE		0x1
```

The host keeps the events it cannot send yet (no free buffer) in order, except that `READY` events are coalesced per
file: only the newest mask of a file waits, so a busy device can never fill the queue with readiness.

### Versioning

The features are the version: a later protocol adds a feature bit, and either side uses what both accepted. The
`reserved` fields are 0 and ignored.

## The host's device model (Nunkernel.Host)

`ManagedDeviceTransport` (internal, `Devices/ManagedDevices/`) is the `IVirtioDevice`. `KernelHost` adds it to its
`VirtioHost` before the kernel starts when `KernelOptions.ManagedDevices` is set (`VirtioHost.Add` takes devices
only then); with the graphics card both are offered, the card first.

- **On CPU 0's thread, inside `Notify`** (never blocking, as `IVirtioDevice` requires): it pops every chain of the
  queue that was kicked. A request's header and payload are copied out there (`Virtqueue.Read`; a chain whose
  lengths disagree with its header, or exceed `max_io`/`max_ioctl`, is answered `-EINVAL`, and a malformed chain
  stops the device as `VirtioHost` does for any model). Event buffers are kept, empty, until there is an event to
  put in one. Cancels cancel and are answered at once.
- **Dispatch.** Each request becomes a work item on the thread pool that calls the handler with a
  `CancellationToken` of its own; when the handler completes, the answer (header and payload, the file's current
  readiness with it) goes back with `Virtqueue.Complete`, from whichever thread that is. The transport keeps it
  and raises the interrupt, as it does for the graphics card's renderer thread. A node may ask for inline dispatch
  (`ManagedDeviceDispatch.Inline`): its handlers are called inside `Notify` itself, on the kernel's thread, and an
  answer they give synchronously is in the used ring when the notify import returns (see
  [Requests](#requests-blocking-and-signals) for other CPUs). Only for handlers that never block (state, buffered
  data); one that does not complete synchronously goes on as a work item.
- **State**: the nodes (id, name, definition, device number once the driver said), the open files (handle → the
  application's `ManagedDeviceFile`, the number of its calls in flight, its readiness and sequence number), the
  requests in flight (id → handle, `CancellationTokenSource`), the event queue. One lock, held only to change them.
- **Lifetimes.** RELEASE takes the file out of the table, cancels nothing (nothing of the guest's is in flight on a
  released file but abandoned requests) and calls `DisposeAsync` once the file's calls have all returned. Removing
  a node sends `NODE_REMOVE`, answers its requests in flight `-ENODEV` (their handlers' tokens cancelled) and
  disposes its files the same way, without waiting for the guest to close them. A device reset (the driver
  unbinds, or the machine ends) does the same for every node.
- **Bounded.** At most `max_nodes` nodes and as many requests in flight as the ring holds; at most 4,096 open files
  (`EMFILE` past that); event buffers are the driver's; payload buffers come from `ArrayPool<byte>.Shared` and go
  back when the answer is written (`Complete` copies today; an overload that takes ownership of a pooled buffer
  saves that copy).
- **Errors.** A handler's exception is the answer's errno (the [table](#errors)); an unexpected one is also logged
  through `LinuxMachineOptions.Log` with the node's name and the op. Nothing a handler or the guest does stops the
  machine.
- **Ready.** The transport counts the driver as up at its first notification of the event queue since a reset (the
  driver makes its buffers available just after `DRIVER_OK`), and `ManagedDevices.Ready` completes once the driver
  has answered `NODE_ADD` for each node announced then (the boot nodes, made before init runs).
- **Driver missing.** `LinuxMachine` fails `ManagedDevices.Ready` (and every
  `AddAsync` waiting on it) with `ManagedDeviceUnavailableException` once the guest's user space is up without it:
  the guest's kwtty server answering, which the machine checks itself while something waits on `Ready` (as
  `SpawnAsync` waits for it). Built-in drivers bind during the initcalls, long before init starts kwtty, so a
  kernel without rlcdev is told apart from one that is still booting. Without vsock there is no such check, and
  `Ready` waits (`AddAsync` takes a token).

## Public API

Everything in `Nunkernel.Host`, namespace `Nunkernel.Devices` (as `IBlockDevice`, `VirtioGpu` and
`VirtioGpuOptions`, since `KernelOptions` and the device model use them too), but the two members of
`LinuxMachineOptions` and `LinuxMachine` in `Nunkernel`.

### Types

```csharp
namespace Nunkernel.Devices;

/// <summary>The C# side of a character device: one object serves a node and opens its files.</summary>
public abstract class ManagedDevice
{
    /// <summary>
    /// A guest program opened the node. Throw <see cref="DeviceException"/> to refuse (EACCES, EBUSY, ...). Called
    /// concurrently for concurrent opens.
    /// </summary>
    public abstract ValueTask<ManagedDeviceFile> OpenAsync(DeviceOpenContext context, CancellationToken cancellationToken);

    /// <summary>A device whose files are made by <paramref name="open"/>.</summary>
    public static ManagedDevice Create(Func<DeviceOpenContext, ManagedDeviceFile> open);

    /// <summary>
    /// A byte pipe in both directions: each open file runs <paramref name="serve"/> with a pipe whose Input is what
    /// the guest writes and whose Output is what it reads; readiness follows the pipes. The file ends for the guest
    /// (end of file, EPOLLHUP) when serve returns, and serve's token is cancelled when the guest closes the file.
    /// </summary>
    public static ManagedDevice FromPipe(Func<IDuplexPipe, CancellationToken, Task> serve, PipeOptions? options = null);
}

/// <summary>
/// An open file of a node: what one open(2) made, shared by the descriptors dup(2) and fork(2) make of it. Its
/// methods may be called concurrently (two guest threads, or a read blocked while another thread writes).
/// </summary>
public abstract class ManagedDeviceFile : IAsyncDisposable
{
    /// <summary>The node the file was opened on (set before the first call).</summary>
    public ManagedDeviceNode Node { get; internal set; } = null!;

    /// <summary>
    /// The file's readiness, which the guest's poll, select and epoll report and wait on. Setting it sends it to the
    /// guest (thread-safe; the latest value wins). <c>In | Out</c> until the file sets it.
    /// </summary>
    public PollEvents Readiness { get; set; }

    /// <summary>Send FLUSH on every close(2) of a descriptor of the file, not only the last.</summary>
    protected bool WantsFlush { get; init; }

    /// <summary>read(2). Return the bytes put in <paramref name="buffer"/>; 0 is the end of the file.</summary>
    public virtual ValueTask<int> ReadAsync(Memory<byte> buffer, DeviceIoContext io, CancellationToken cancellationToken)
        => throw new DeviceException(LinuxErrno.EINVAL);

    /// <summary>write(2). Return the bytes taken (fewer is a short write).</summary>
    public virtual ValueTask<int> WriteAsync(ReadOnlyMemory<byte> data, DeviceIoContext io, CancellationToken cancellationToken)
        => throw new DeviceException(LinuxErrno.EINVAL);

    /// <summary>ioctl(2). Return the syscall's value (≥ 0).</summary>
    public virtual ValueTask<long> IoctlAsync(DeviceIoctl ioctl, CancellationToken cancellationToken)
        => throw new DeviceException(LinuxErrno.ENOTTY);

    /// <summary>close(2) of one descriptor, when <see cref="WantsFlush"/>.</summary>
    public virtual ValueTask FlushAsync(CancellationToken cancellationToken) => default;

    /// <summary>fsync(2), fdatasync(2).</summary>
    public virtual ValueTask FsyncAsync(bool dataOnly, CancellationToken cancellationToken) => default;

    /// <summary>The guest closed the file for the last time, or the node went away; after every call has returned.</summary>
    public virtual ValueTask DisposeAsync() => default;
}

/// <summary>Who opened a node, and how.</summary>
public readonly record struct DeviceOpenContext(
    int ProcessId, int ThreadId, uint UserId, uint GroupId, string Command, DeviceOpenFlags Flags)
{
    /// <summary>O_ACCMODE of the flags.</summary>
    public FileAccess Access => ((int)Flags & 3) switch { 0 => FileAccess.Read, 1 => FileAccess.Write, _ => FileAccess.ReadWrite };
}

/// <summary>One read, write or ioctl.</summary>
public readonly record struct DeviceIoContext(long Offset, DeviceOpenFlags Flags, int ProcessId)
{
    /// <summary>O_NONBLOCK: answer EAGAIN rather than wait.</summary>
    public bool NonBlocking => (Flags & DeviceOpenFlags.NonBlocking) != 0;
}

/// <summary>An ioctl(2): its command, its argument, and the bytes copied in and out by the command's encoding.</summary>
public sealed class DeviceIoctl
{
    public IoctlCommand Command { get; }
    /// <summary>The argument as the guest passed it: a value, or the guest's pointer to <see cref="Input"/>/<see cref="Output"/>.</summary>
    public ulong Argument { get; }
    public DeviceIoContext Io { get; }
    /// <summary>The Command.Size bytes at the argument, for _IOC_WRITE.</summary>
    public ReadOnlyMemory<byte> Input { get; }
    /// <summary>The Command.Size bytes written back to the argument, for _IOC_READ; a copy of Input for _IOC_READ|_IOC_WRITE, else zeros.</summary>
    public Memory<byte> Output { get; }

    public T ReadInput<T>() where T : unmanaged;          // MemoryMarshal.Read, checked against Command.Size
    public void WriteOutput<T>(in T value) where T : unmanaged;
}

/// <summary>An ioctl command number in Linux's generic encoding (the guest is arm64).</summary>
public readonly record struct IoctlCommand(uint Value)
{
    public IoctlDirection Direction => (IoctlDirection)(Value >> 30);
    public int Size => (int)(Value >> 16) & 0x3FFF;
    public byte Type => (byte)(Value >> 8);
    public byte Number => (byte)Value;

    public static IoctlCommand None(char type, byte number);                                  // _IO
    public static IoctlCommand Read<T>(char type, byte number) where T : unmanaged;           // _IOR(type, number, T)
    public static IoctlCommand Write<T>(char type, byte number) where T : unmanaged;          // _IOW
    public static IoctlCommand ReadWrite<T>(char type, byte number) where T : unmanaged;      // _IOWR
}

[Flags] public enum IoctlDirection { None = 0, Write = 1, Read = 2 }

/// <summary>poll(2) and epoll(7) events, with Linux's values.</summary>
[Flags]
public enum PollEvents : uint
{
    None = 0, In = 0x1, Priority = 0x2, Out = 0x4, Error = 0x8, HangUp = 0x10, ReadHangUp = 0x2000,
}

[Flags]
public enum DeviceOpenFlags { /* Linux's values on arm64 */ NonBlocking = 0x800, Append = 0x400, Sync = 0x101000, /* ... */ }

/// <summary>An errno for the guest.</summary>
public sealed class DeviceException(LinuxErrno error, string? message = null) : IOException(message ?? error.ToString())
{
    public LinuxErrno Error { get; } = error;
}

/// <summary>Linux's errno values, by their C names.</summary>
public enum LinuxErrno { EPERM = 1, ENOENT = 2, EINTR = 4, EIO = 5, ENXIO = 6, EBADF = 9, EAGAIN = 11, ENOMEM = 12,
    EACCES = 13, EFAULT = 14, EBUSY = 16, ENODEV = 19, EINVAL = 22, EMFILE = 24, ENOTTY = 25, ENOSPC = 28,
    ESPIPE = 29, EPIPE = 32, ERANGE = 34, ENOSYS = 38, EOVERFLOW = 75, ETIMEDOUT = 110, /* ... */ }
```

```csharp
namespace Nunkernel.Devices;

public sealed record ManagedDevicesOptions
{
    /// <summary>The nodes there at boot, before the guest's init runs.</summary>
    public IReadOnlyList<ManagedDeviceDefinition> Devices { get; init; } = [];
    /// <summary>Nodes at once (the minors the guest reserves), 1–256.</summary>
    public int MaxNodes { get; init; } = 64;
    /// <summary>The largest payload of one read or write request; a larger read(2) or write(2) is split or short.</summary>
    public int MaxTransferSize { get; init; } = 64 * 1024;
}

/// <summary>A node: its name under /dev, the object that serves it, and its attributes.</summary>
public sealed record ManagedDeviceDefinition(string Name, ManagedDevice Device)
{
    public UnixFileMode Mode { get; init; } = UnixFileMode.UserRead | UnixFileMode.UserWrite
        | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite;
    public uint UserId { get; init; }
    public uint GroupId { get; init; }
    /// <summary>lseek(2) works, and reads and writes get the file position; otherwise the node is a stream.</summary>
    public bool Seekable { get; init; }
    /// <summary>What SEEK_END is relative to, for a seekable node.</summary>
    public long Size { get; init; }
    public ManagedDeviceDispatch Dispatch { get; init; } = ManagedDeviceDispatch.ThreadPool;
}

public enum ManagedDeviceDispatch
{
    /// <summary>Handlers run on the thread pool (the default).</summary>
    ThreadPool,
    /// <summary>Handlers start on the kernel's thread, inside the guest's request: only for handlers that never block.</summary>
    Inline,
}

public sealed class ManagedDeviceCollection : IReadOnlyCollection<ManagedDeviceNode>
{
    /// <summary>
    /// Completes when the guest's driver is up and has made the nodes given at boot; faults
    /// (ManagedDeviceUnavailableException) when the guest booted without it.
    /// </summary>
    public Task Ready { get; }
    /// <summary>Adds a node; completes when /dev/NAME exists in the guest.</summary>
    public ValueTask<ManagedDeviceNode> AddAsync(ManagedDeviceDefinition definition, CancellationToken cancellationToken = default);
    public ValueTask<ManagedDeviceNode> AddAsync(string name, ManagedDevice device, CancellationToken cancellationToken = default);
}

public sealed class ManagedDeviceNode : IAsyncDisposable
{
    public string Name { get; }
    public string Path => "/dev/" + Name;
    public ManagedDeviceDefinition Definition { get; }
    public int Major { get; }
    public int Minor { get; }
    /// <summary>The node's open files now.</summary>
    public int OpenFiles { get; }
    /// <summary>A seekable node's new size (NODE_SIZE).</summary>
    public void SetSize(long size);
    /// <summary>Removes the node from the guest (completes when /dev/NAME is gone) and disposes its open files.</summary>
    public ValueTask RemoveAsync(CancellationToken cancellationToken = default);
    public ValueTask DisposeAsync();   // RemoveAsync
}
```

```csharp
namespace Nunkernel;

public sealed record LinuxMachineOptions
{
    // ...
    /// <summary>Offer rlcdev: character devices of the guest served by <see cref="ManagedDevice"/>s. Null, the default, offers nothing.</summary>
    public ManagedDevicesOptions? ManagedDevices { get; init; }
}

public sealed class LinuxMachine
{
    // ...
    /// <summary>The nodes served by this machine, or null without <see cref="LinuxMachineOptions.ManagedDevices"/>.</summary>
    public ManagedDeviceCollection? ManagedDevices { get; }
}
```

Why these shapes:

- **Async methods with a token.** The guest's thread waits in the kernel, not on a host thread, so a handler may
  await anything; the token is the guest's signal (and the node's removal). `ValueTask` keeps the synchronous
  answers (most of them) free of allocations.
- **Exceptions for errno.** A handler throws `DeviceException(LinuxErrno.EAGAIN)` where a C driver returns
  `-EAGAIN`. A throw costs a few microseconds on .NET 10, and a request already costs a trip through the virtqueue
  and an interrupt; a result type would make every handler's signature worse for what is a rare path but in
  non-blocking reads, which `FromPipe` and the readiness mask make rarer still (a poller reads when the mask says
  so).
- **Readiness as a property.** It is state the file has, which the host changes when its own state changes (data
  arrived, a buffer drained); the transport turns each change into an event or the next answer. An event per
  change and a sequence number make it impossible to lose a wake-up, and the guest's `poll` costs nothing.
- **`IoctlCommand` from a C# struct.** `IoctlCommand.Read<SensorReading>('S', 1)` computes `_IOR('S', 1, ...)`
  with the struct's size (`sizeof(T)`), so the command numbers of the C header and of the C# code agree as long as
  the struct has the C layout (sequential, the guest's LP64 sizes). Commands are compared with `==`, or switched on
  by `Command.Value` against constants.
- **The node as a disposable.** Removing a device is disposing what `AddAsync` returned, as with `PortForward`
  and `GuestMount`.

### Errors

| The handler | The guest's call |
|---|---|
| returns | the value (bytes, the ioctl's value) |
| throws `DeviceException(e)` | fails with `e` (1 to 511; larger ones are the kernel's own, and are `EIO`, logged) |
| throws `OperationCanceledException` after the guest's signal | `EINTR`, restarted under `SA_RESTART` |
| throws `NotSupportedException` | `ENOTTY` for an ioctl, else `EINVAL` |
| throws anything else | `EIO` (and the exception is logged) |
| returns more than was asked | `EIO` (logged) |
| the node was removed | `ENODEV`, from the driver, without asking the host |

### Rules

- `OpenAsync` and every method of a file may be called concurrently, from thread-pool threads; a file's methods
  never after its `DisposeAsync` has started, and `DisposeAsync` once, after all of them have returned.
- The `Memory<byte>` a read or an ioctl gets, and the `ReadOnlyMemory<byte>` a write gets, are valid until the call
  returns (they are pooled).
- `Inline` handlers run on the kernel's own thread: one that blocks stops the guest's CPU 0.
- `ManagedDeviceCollection` works before `StartAsync` (the nodes are announced when the driver starts) and after
  the machine has stopped (`AddAsync` throws `ObjectDisposedException`).

## Snapshots

Milestone 1 refuses `SnapshotAsync` on a machine with managed devices, as it does for the graphics card: the
transport's state (the queues' rings and positions, the chains taken and not answered) is not in a snapshot.

Milestone 4 saves it: kwvirtio's state per device in `KernelSnapshot` (status, features, each queue's addresses and
`LastAvail`) and the transport's (the nodes: id, name, minor; the event buffers it holds; the requests in flight,
which a restore answers `-ENODEV` at once). A restore needs a `ManagedDevicesOptions` whose `Devices` give every node
of the snapshot by name (as `RestoreMounts` gives every mount); open files do not survive (the driver's restore
notifier hangs them up, as kwvsock resets its connections), but the guest's descriptors of them stay valid and
fail with `ENODEV` until closed.

## Robustness and security

The guest is the untrusted side, as for every device: the transport checks every length against its chain and
the configuration before it copies, refuses handles and node ids it did not give, and answers an unknown op
`-ENOSYS`. A handler only sees bytes the guest put in its request and gives bytes the guest asked for at most; it
cannot reach guest memory otherwise (caller memory, M3, copies through the driver in the caller's context, so the
kernel's access checks apply). A misbehaving handler (slow, throwing, never completing) can hang the guest's calls
on its own node and nothing else: requests of other nodes go on, `SIGKILL` still ends the guest's waiter, and the
ring's entries of abandoned requests come back when the handler completes or the node is removed.

In the guest, the node's mode, owner and group are the access control; the device cgroup and the containers'
own `/dev` (below) apply as to any device.

## Performance

An operation is: the request's allocation and copy in the guest, the kick (an import on CPU 0; kwvirtio sends
another CPU's there), a work item on the host, the handler, the answer kept and `WASM_IRQ_VIRTIO` raised, the
kernel's interrupt writing it, and the waiter woken. With `Inline` dispatch and a synchronous handler, the answer is
there when the kick returns, and only the copies are left. Milestone 1 measures the round trip for both
(`read` of one byte, `ioctl` with a 64-byte argument, 64 KiB reads) against a kwtty round trip and a 9p `stat`, and
the steps in [Reads and writes](#reads-and-writes) are taken only if large transfers need them.

## Containers

`docker run --device /dev/HOSTNAME:/dev/NAME` cannot pass a host device into a guest, but the containers engine
could pass a managed one: a `ContainerSpec` entry that names a `ManagedDevice` (or, through the daemon, a factory
registered under a name), added to the sandbox's machine and, since the container's `/dev` is a tmpfs of its own,
`mknod`ed there by the container's `init` with the node's major and minor. Not part of the milestones below.

## Testing

- **Unit tests** (`tests/Nunkernel.Host.Test`), with the existing `VirtioDriver` (a C# stand-in for kwvirtio and a
  driver, on a `LinearMemory`) playing rlcdev: nodes announced at the first event kick, OPEN/READ/WRITE/IOCTL
  answered, a held READ answered after a CANCEL with `-EINTR` and with data, readiness events coalesced, sequence
  numbers, malformed requests (lengths, unknown handles, oversized payloads), removal with requests in flight,
  `DisposeAsync` after the last call, inline dispatch answering inside the kick.
- **Integration tests** (`tests/Nunkernel.Test/ManagedDeviceTests.cs`): BusyBox in the base shell, on one CPU and
  on two, for the nodes at boot, their modes, owners and device numbers (`stat`), reads at an offset (`cat`, `dd
  skip=`), writes, an `_IOR` ioctl (`blockdev --getsize64`, `BLKGETSIZE64`), poll (the shell's `read -t`, which
  polls before each byte) on a node that becomes readable later and on one that never does, a `FromPipe` echo, and
  a signal during a read the host holds (`timeout`); a read that fails with `EAGAIN` while every event buffer is
  used, whose answer alone clears `EPOLLIN`; nodes added and removed while the guest runs, one of them removed while
  a shell holds it open, and names that `/dev` has already refused.

## Milestones

1. **The driver and the host's core.** rlcdev with OPEN, RELEASE, READ, WRITE, IOCTL (encoded commands), FLUSH,
   FSYNC, readiness and SIGIO, nodes at boot and hot-plugged, removal and hang-up; the patch in unkernel's Linux
   series (`kernel/patches/` gains a patch to unkernel that adds it, its defconfig line and the series entry), the
   kernel rebuilt (`eng/build-kernel.sh`, `eng/update-kernel.sh`); `ManagedDeviceTransport`, the public API without
   the helpers, the unit and integration tests; snapshots refused. Built, with the helpers of milestone 2.
2. **The helpers and the CLI.** `ManagedDevice.Create`, `FromPipe` (built); a sample (`samples/`) with a device of
   each kind; a CLI option for trying it (`--device NAME=echo`, a loopback device) and the measurements of
   [Performance](#performance).
3. **Memory.** `RLCDEV_F_MMAP`: a node may have a shared region (its size in `NODE_ADD`), which the driver allocates
   from contiguous pages, gives the host by address (`ManagedDeviceNode.SharedMemory`: a `Memory<byte>` over guest
   memory, read and written in place, as kwshm's exports) and maps for `mmap` with `MAP_SHARED`; whether
   `remap_pfn_range()` into kwemu's user address space works as for kwfb and the DRM GEM objects is checked first.
   `RLCDEV_F_CALLER_MEMORY`: `DeviceIoctl.ReadCallerAsync(address, length)` and `WriteCallerAsync(address, bytes)`
   for pointers inside an argument.
4. **Snapshots** as above.

## Open questions

- Names that other drivers' nodes have (`null`, `tty`): devtmpfs keeps the existing node and `device_add()` does not
  fail, so the driver cannot tell (the node is then in sysfs but not in `/dev`); the host could refuse a list of the
  kernel's names, or the driver could look the name up in devtmpfs first.
- Whether the host should see each `close(2)` (FLUSH) by default: FUSE sends it always, a C driver rarely needs it.
- uevent variables of the host's choosing (`RLCDEV_TAG=...` in `/sys/class/rlcdev/NAME/uevent`), for guests with
  rules of their own.
- A `Stream`-based helper (`ManagedDevice.FromStream`) beside `FromPipe`, for host streams that have no readiness
  (a background reader that fills a buffer and sets `In`).
