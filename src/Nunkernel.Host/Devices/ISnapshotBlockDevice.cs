namespace Nunkernel.Devices;

/// <summary>
/// A disk as a snapshot records it (upstream's DiskSnapshotState). Disks are not copied into a snapshot: a restore needs
/// the same disks, unchanged, and checks them by these values.
/// </summary>
/// <param name="Name">For messages, and for a host to find the disk again: a path, say.</param>
/// <param name="Identity">Which disk: the same across processes for the same content source.</param>
/// <param name="Generation">The write generation: differs whenever the content may differ.</param>
/// <param name="Stamp">What changes when another program writes the disk (a file's size and modification time), if known.</param>
public sealed record DiskSnapshotState(string Name, string Identity, long Generation, string? Stamp = null);

/// <summary>
/// A block device that can be part of a snapshot (<see cref="Nunkernel.Host.KernelHost.SnapshotAsync"/>). A disk without it
/// makes a snapshot fail.
/// </summary>
/// <remarks>
/// The generation must go up before the first write after the disk is opened and after each <see cref="Seal"/>, and
/// stay where it is otherwise: a restore accepts a disk only if nothing wrote it since the snapshot, neither the guest
/// running on after it nor a later boot nor another program.
/// </remarks>
public interface ISnapshotBlockDevice
{
    /// <summary>The disk's state now.</summary>
    /// <exception cref="InvalidOperationException">The disk cannot be in a snapshot now (the message says why).</exception>
    DiskSnapshotState GetSnapshotState();

    /// <summary>
    /// Called at a snapshot's consistent point, with no request in flight and nothing running in the guest: makes the
    /// content durable, and the next write starts a new generation. Returns the state the snapshot records. Called on a
    /// kernel thread: it may block for as long as the content takes to become durable.
    /// </summary>
    /// <exception cref="InvalidOperationException">The disk cannot be in a snapshot now (the message says why).</exception>
    DiskSnapshotState Seal();
}

/// <summary>Checks a machine's disks against a snapshot's.</summary>
public static class DiskSnapshots
{
    /// <summary>
    /// Why <paramref name="disks"/> cannot resume a snapshot with the disks <paramref name="saved"/>, or null if they
    /// can: as many disks, each with the same identity, generation and stamp. A disk that changed after the snapshot
    /// would not match the restored kernel's caches (its file systems would be corrupted).
    /// </summary>
    public static string? Mismatch(IReadOnlyList<DiskSnapshotState> saved, IReadOnlyList<IBlockDevice> disks)
    {
        for (int i = 0; i < Math.Max(saved.Count, disks.Count); i++)
        {
            string name = $"wd{(char)('a' + i)}";
            if (i >= disks.Count) return $"disk {name} ({saved[i].Name}) is missing: the snapshot has {saved.Count} disk(s), {disks.Count} given";
            if (i >= saved.Count) return $"disk {name} was not in the snapshot: it has {saved.Count} disk(s), {disks.Count} given";
            var s = saved[i];
            if (disks[i] is not ISnapshotBlockDevice d) return $"disk {name} cannot be checked against the snapshot (it is not an {nameof(ISnapshotBlockDevice)})";
            DiskSnapshotState now;
            try
            {
                now = d.GetSnapshotState();
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                return $"disk {name}: {ex.Message}";
            }
            if (now.Identity != s.Identity) return $"disk {name} ({now.Name}) is not the disk of the snapshot ({s.Name})";
            if (now.Generation != s.Generation)
                return $"disk {name} ({now.Name}) was written after the snapshot (generation {now.Generation}, the snapshot has {s.Generation})";
            if ((now.Stamp ?? "") != (s.Stamp ?? ""))
                return $"disk {name} ({now.Name}) was changed by another program after the snapshot ({s.Stamp ?? "-"}, now {now.Stamp ?? "-"})";
        }
        return null;
    }
}
