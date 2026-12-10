using Nunkernel.Devices;
using Nunkernel.Runtime.Execution;

namespace Nunkernel.Host.Test;

/// <summary>Snapshots without a kernel: the memory copy, the file format, disk identities and the checks of a restore.</summary>
public class SnapshotTests
{
    private const int Page = 4096, Chunk = SnapshotMemory.ChunkSize;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string TempFile()
    {
        string path = Path.Combine(Path.GetTempPath(), $"nunkernel-snapshot-{Guid.NewGuid():N}.img");
        File.WriteAllBytes(path, new byte[1 << 20]);
        return path;
    }

    private static void Delete(string path)
    {
        File.Delete(path);
        File.Delete(path + ".kwsnap");
    }

    [Fact]
    public void TheCopyLeavesOutFreePagesAndZeroChunks()
    {
        using var memory = LinearMemory.Allocate(8); // 512 KiB: 8 chunks, 128 pages
        memory.WriteU8(0, 1);                        // chunk 0: page 0
        memory.WriteU8(Chunk + 5 * Page, 2);         // chunk 1: page 5, free
        memory.WriteU8(Chunk + 6 * Page, 3);         // chunk 1: page 6
        memory.WriteU8(3 * Chunk + 9 * Page, 4);     // chunk 3: page 9, every page of the chunk free
        memory.WriteU8(7 * Chunk + Chunk - 1, 5);    // chunk 7: past the free map
        var free = new byte[16];
        free[(16 + 5) / 8] |= 1 << ((16 + 5) % 8);
        free[6] = free[7] = 0xFF;                    // pages 48 to 63: chunk 3

        var copy = SnapshotMemory.Copy(memory, free, 100, out long freeBytes);

        Assert.Equal(memory.Size, (ulong)copy.Size);
        Assert.Equal(3, copy.ChunkCount);            // 0, 1 and 7
        Assert.Equal(17L * Page, freeBytes);
        var b = new byte[1];
        copy.Read(0, b);
        Assert.Equal(1, b[0]);
        copy.Read(Chunk + 5 * Page, b);
        Assert.Equal(0, b[0]);                       // free: zero in the copy
        copy.Read(Chunk + 6 * Page, b);
        Assert.Equal(3, b[0]);
        copy.Read(3 * Chunk + 9 * Page, b);
        Assert.Equal(0, b[0]);
        copy.Read(8 * Chunk - 1, b);
        Assert.Equal(5, b[0]);
    }

    [Fact]
    public void ARestoreClearsWhatInstantiationWroteAndCopiesTheRest()
    {
        using var source = LinearMemory.Allocate(4);
        source.WriteU64(8, 0x1122334455667788);
        source.WriteU64(3 * Chunk + 16, 42);
        var copy = SnapshotMemory.Copy(source, default, 0, out _);
        Assert.Equal(2, copy.ChunkCount);

        using var target = LinearMemory.Allocate(4);
        target.WriteU64(Chunk + 100, 7);             // data the fresh instance has where the snapshot has none
        target.WriteU64(2 * Chunk + 100, 9);         // above the dirty end: left alone (nothing writes there)
        copy.RestoreInto(target, dirtyEnd: 2 * Chunk);
        Assert.Equal(0x1122334455667788UL, target.ReadU64(8));
        Assert.Equal(0UL, target.ReadU64(Chunk + 100));
        Assert.Equal(9UL, target.ReadU64(2 * Chunk + 100));
        Assert.Equal(42UL, target.ReadU64(3 * Chunk + 16));

        using var other = LinearMemory.Allocate(5);
        Assert.Throws<InvalidOperationException>(() => copy.RestoreInto(other, 0));
    }

    [Fact]
    public void TheFileFormatRoundTrips()
    {
        using var memory = LinearMemory.Allocate(4);
        memory.WriteU32(2 * Chunk + 12, 0xDEADBEEF);
        var snapshot = new KernelSnapshot
        {
            Fingerprint = "Linux version 7.3.8+ (test) #1 SMP",
            Cpus = 2,
            Memory = SnapshotMemory.Copy(memory, default, 0, out _),
            FreeBytes = 12345 * Page,
            MonotonicNanoseconds = 3_141_592_653,
            ConsoleSize = 24 << 16 | 80,
            Input = "ls\r"u8.ToArray(),
            Disks = [new DiskSnapshotState("/x/alpine.erofs", "distro size=1048576 head=0011", 0, "size=1 mtime=2"), new DiskSnapshotState("/x/data.img", "file uid=ab size=4096", 3)],
            Devices = new DeviceSnapshots
            {
                Vsock = new VsockSnapshot(true, 3, 65536)
                {
                    Mounts =
                    [
                        new MountSnapshot("/mnt/share", "/home/me/share", ReadOnly: true)
                        {
                            Export = "fs2",
                            Connection = new VsockConnectionSnapshot(564, 1725261452, 365, 365, 300, 262144, 881, 0xFFFFFFF0),
                            MessageSize = 131072,
                            Fids =
                            [
                                new P9FidSnapshot(0, "/", P9FileType.Directory) { Listing = [(".", P9FileType.Directory), ("a", P9FileType.Symlink)] },
                                new P9FidSnapshot(4, "/held.txt", P9FileType.File) { Open = true, Read = true },
                                new P9FidSnapshot(5, "/gone.txt", P9FileType.File) { Open = true, Write = true, Orphan = true, Gone = true },
                            ],
                        },
                    ],
                    Commands =
                    [
                        new CommandSnapshot("myapp") { Paths = [new("/usr/local/bin/myapp", CommandPathKind.Boot), new("/opt/x/myapp", CommandPathKind.Bind)] },
                        new CommandSnapshot("plain"),
                    ],
                },
                Network = new NetworkSnapshot([0x52, 0x54, 0, 0x12, 0x34, 0x56]),
                Shm = new ShmSnapshot(true, [new ShmExportSnapshot(7, 3, 2, 8192, [0x10000, 0x11000])]),
            },
        };
        var stream = new MemoryStream();
        snapshot.WriteTo(stream);
        Assert.Equal("KWSNAP1\n"u8.ToArray(), stream.ToArray()[..8]);
        stream.Position = 0;
        var read = KernelSnapshot.ReadFrom(stream);

        Assert.Equal(snapshot.Fingerprint, read.Fingerprint);
        Assert.Equal(2, read.Cpus);
        Assert.Equal(snapshot.Memory.Size, read.Memory.Size);
        Assert.Equal(1, read.Memory.ChunkCount);
        var word = new byte[4];
        read.Memory.Read(2 * Chunk + 12, word);
        Assert.Equal(0xDEADBEEF, BitConverter.ToUInt32(word));
        Assert.Equal(snapshot.FreeBytes, read.FreeBytes);
        Assert.Equal(snapshot.MonotonicNanoseconds, read.MonotonicNanoseconds);
        Assert.Equal(snapshot.ConsoleSize, read.ConsoleSize);
        Assert.Equal(snapshot.Input, read.Input);
        Assert.Equal(snapshot.Disks, read.Disks);
        Assert.Equal("/x/alpine.erofs", read.DistroDisk?.Name);
        Assert.Equal((true, 3u, 65536u), (read.Devices.Vsock!.Started, read.Devices.Vsock.GuestCid, read.Devices.Vsock.RxMax));
        var mount = Assert.Single(read.Devices.Vsock.Mounts);
        var savedMount = snapshot.Devices.Vsock!.Mounts[0];
        Assert.Equal(("/mnt/share", "/home/me/share", true, "fs2", 131072), (mount.GuestPath, mount.HostDirectory, mount.ReadOnly, mount.Export, mount.MessageSize));
        Assert.Equal(savedMount.Connection, mount.Connection);
        Assert.Equal(3, mount.Fids.Count);
        Assert.Equal([(".", P9FileType.Directory), ("a", P9FileType.Symlink)], mount.Fids[0].Listing!);
        Assert.Equal(savedMount.Fids[1], mount.Fids[1]);
        Assert.Equal(savedMount.Fids[2] with { Write = false }, mount.Fids[2] with { Listing = null }); // an orphan is not opened again
        Assert.Equal(["myapp", "plain"], read.Devices.Vsock.Commands.Select(c => c.Name));
        Assert.Equal([new("/usr/local/bin/myapp", CommandPathKind.Boot), new CommandPathSnapshot("/opt/x/myapp", CommandPathKind.Bind)], read.Devices.Vsock.Commands[0].Paths);
        Assert.Empty(read.Devices.Vsock.Commands[1].Paths);
        Assert.Equal(snapshot.Devices.Network!.Mac, read.Devices.Network!.Mac);
        var export = Assert.Single(read.Devices.Shm!.Exports);
        Assert.Equal((7u, 3u, 2u, 8192UL), (export.Id, export.Flags, export.Generation, export.Size));
        Assert.Equal([0x10000u, 0x11000u], export.Pages);
    }

    [Fact]
    public void DevicesThatHadNotStartedStayConfiguredInTheFile()
    {
        using var memory = LinearMemory.Allocate(1);
        var snapshot = new KernelSnapshot
        {
            Fingerprint = "f",
            Memory = SnapshotMemory.Copy(memory, default, 0, out _),
            Devices = new DeviceSnapshots { Vsock = new VsockSnapshot(false, 0, 0), Network = new NetworkSnapshot(null) },
        };
        var stream = new MemoryStream();
        snapshot.WriteTo(stream);
        stream.Position = 0;
        var read = KernelSnapshot.ReadFrom(stream);
        Assert.False(read.Devices.Vsock!.Started);
        Assert.Null(read.Devices.Network!.Mac);
        Assert.Null(read.Devices.Shm);
        Assert.Null(read.DistroDisk);
        Assert.Equal(0, read.Memory.ChunkCount);
    }

    [Fact]
    public void AnythingButASnapshotIsRefused()
    {
        Assert.Throws<InvalidDataException>(() => KernelSnapshot.ReadFrom(new MemoryStream("KWSNAP2\n...."u8.ToArray())));
        Assert.Throws<EndOfStreamException>(() => KernelSnapshot.ReadFrom(new MemoryStream("KWSN"u8.ToArray())));
    }

    [Fact]
    public async Task SavedToAFileAndLoadedAgain()
    {
        string path = Path.Combine(Path.GetTempPath(), $"nunkernel-{Guid.NewGuid():N}.snap");
        try
        {
            using var memory = LinearMemory.Allocate(2);
            memory.WriteU8(77, 77);
            var snapshot = new KernelSnapshot { Fingerprint = "f", Memory = SnapshotMemory.Copy(memory, default, 0, out _) };
            await snapshot.SaveAsync(path, Token);
            var read = await KernelSnapshot.LoadAsync(path, Token);
            var b = new byte[1];
            read.Memory.Read(77, b);
            Assert.Equal(77, b[0]);
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".*.tmp"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task AWritableFileCountsItsGenerationsInASidecar()
    {
        string path = TempFile();
        try
        {
            using (var disk = new FileBlockDevice(path))
            {
                var first = disk.GetSnapshotState();
                Assert.Equal(0, first.Generation);
                Assert.False(File.Exists(disk.SidecarPath)); // made by the first snapshot only
                await disk.WriteAsync(0, new byte[512], Token);
                Assert.Equal(1, disk.GetSnapshotState().Generation);
                await disk.WriteAsync(512, new byte[512], Token);
                Assert.Equal(1, disk.GetSnapshotState().Generation); // one generation until the next seal

                var sealedState = disk.Seal();
                Assert.Equal(1, sealedState.Generation);
                Assert.True(File.Exists(disk.SidecarPath));
                Assert.Equal(sealedState, disk.GetSnapshotState());
            }
            // Another process (here another open) sees the same state, until it writes
            using (var again = new FileBlockDevice(path))
            {
                var state = again.GetSnapshotState();
                Assert.Equal(1, state.Generation);
                Assert.Contains("uid=", state.Identity);
                Assert.Null(DiskSnapshots.Mismatch([state], [again]));
                await again.WriteAsync(0, new byte[512], Token);
                Assert.Equal(2, again.GetSnapshotState().Generation);
                Assert.Contains("written after the snapshot", DiskSnapshots.Mismatch([state], [again]));
            }
            using (var third = new FileBlockDevice(path))
                Assert.Equal(2, third.GetSnapshotState().Generation); // stored before the data it covers
        }
        finally
        {
            Delete(path);
        }
    }

    [Fact]
    public void AReadOnlyFileIsKnownByItsContentAndStamp()
    {
        string path = TempFile();
        try
        {
            DiskSnapshotState state;
            using (var disk = new FileBlockDevice(path, readOnly: true))
            {
                state = disk.Seal();
                Assert.StartsWith("file-ro size=1048576 head=", state.Identity);
                Assert.Equal(0, state.Generation);
            }
            using (var same = new FileBlockDevice(path, readOnly: true))
                Assert.Null(DiskSnapshots.Mismatch([state], [same]));

            // Another program writes the image: another stamp
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-5));
            using (var changed = new FileBlockDevice(path, readOnly: true))
                Assert.Contains("changed by another program", DiskSnapshots.Mismatch([state], [changed]));

            // Another content: another identity
            using (var f = File.OpenWrite(path)) f.Write([1, 2, 3]);
            using (var other = new FileBlockDevice(path, readOnly: true))
                Assert.Contains("is not the disk of the snapshot", DiskSnapshots.Mismatch([state], [other]));
        }
        finally
        {
            Delete(path);
        }
    }

    [Fact]
    public async Task AnInMemoryOverlayCanBeInASnapshotOnlyUnwritten()
    {
        string path = TempFile();
        try
        {
            using var file = new FileBlockDevice(path, readOnly: true);
            using var overlay = new MemoryBlockDevice(file);
            var state = overlay.Seal();
            Assert.StartsWith("overlay file-ro ", state.Identity);
            using (var fresh = new MemoryBlockDevice(new FileBlockDevice(path, readOnly: true), ownsBase: true))
                Assert.Null(DiskSnapshots.Mismatch([state], [fresh]));

            await overlay.WriteAsync(0, new byte[512], Token);
            Assert.Throws<InvalidOperationException>(() => overlay.GetSnapshotState());
            Assert.Contains("cannot be in a snapshot", DiskSnapshots.Mismatch([state], [overlay]));

            using var empty = new MemoryBlockDevice(1 << 20);
            Assert.Equal("memory size=1048576", empty.Seal().Identity);
        }
        finally
        {
            Delete(path);
        }
    }

    [Fact]
    public void ARestoreNeedsTheSameDisksAndDevices()
    {
        using var a = new MemoryBlockDevice(1 << 20);
        using var b = new MemoryBlockDevice(2 << 20);
        var saved = new[] { a.GetSnapshotState() };
        Assert.Null(DiskSnapshots.Mismatch(saved, [a]));
        Assert.Contains("is missing", DiskSnapshots.Mismatch([.. saved, b.GetSnapshotState()], [a]));
        Assert.Contains("was not in the snapshot", DiskSnapshots.Mismatch(saved, [a, b]));
        Assert.Contains("is not the disk of the snapshot", DiskSnapshots.Mismatch(saved, [b]));

        byte[] mac = [0x52, 0x54, 0, 0x12, 0x34, 0x56];
        var devices = new DeviceSnapshots { Vsock = new VsockSnapshot(true, 3, 4096), Network = new NetworkSnapshot(mac) };
        Assert.Null(devices.Mismatch(vsock: true, network: true, mac, shm: false));
        Assert.Contains("has a vsock device", devices.Mismatch(vsock: false, network: true, mac, shm: false));
        Assert.Contains("no shm device", devices.Mismatch(vsock: true, network: true, mac, shm: true));
        Assert.Contains("another MAC", devices.Mismatch(vsock: true, network: true, [0x52, 0x54, 0, 0x12, 0x34, 0x57], shm: false));
    }
}
