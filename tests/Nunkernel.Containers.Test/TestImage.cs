using System.Text.Json.Nodes;
using Nunkernel.Containers.Sandboxes;

namespace Nunkernel.Containers.Test;

/// <summary>
/// The image of the tests that boot containers, made from the guest's own BusyBox (a static aarch64 binary), for
/// <see cref="FakeRegistry"/>: those tests need no network.
/// </summary>
internal static class TestImage
{
    public const string Reference = FakeRegistry.Host + "/test/busybox:1";

    /// <summary>The image (the guest's BusyBox is read once, from a machine booted for it).</summary>
    public static Task<FakeImage> BuildAsync() => Image.Value;

    /// <summary>The program that runs a container's machine in a helper process: nunc, built next to the tests.</summary>
    public static SandboxHelperCommand Helper { get; } = new(Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "nunc.exe" : "nunc"), ["__sandbox"]);

    private static readonly Lazy<Task<FakeImage>> Image = new(async () =>
    {
        string disk = Path.Combine(Path.GetTempPath(), "nunkernel-busybox-" + Guid.NewGuid().ToString("N") + ".img");
        try
        {
            await using var sandbox = await Sandbox.BootAsync(new SandboxOptions { DiskPath = disk, MemoryMiB = 256, DiskSize = 64 << 20 }, CancellationToken.None);
            await using var process = await sandbox.Machine.SpawnAsync("/bin/busybox", ["cat", "/bin/busybox"],
                new GuestProcessOptions { User = "root", WorkingDirectory = "/" });
            await process.StandardInput.DisposeAsync();
            var bytes = new MemoryStream();
            await process.StandardOutput.CopyToAsync(bytes);
            await process.Exited;
            return Build(bytes.ToArray());
        }
        finally
        {
            File.Delete(disk);
        }
    });

    private static readonly string[] Applets = ["sh", "cat", "echo", "env", "grep", "head", "hostname", "id", "ls", "nc", "printf", "pwd", "rm", "sleep", "stty", "test", "true", "tty", "wc"];

    /// <summary>
    /// BusyBox and its applets in /bin, a user (app, 1000:1001), and a second layer that deletes a file and
    /// replaces a directory's contents (whiteouts).
    /// </summary>
    private static FakeImage Build(byte[] busybox)
    {
        var first = new TarBuilder()
            .Directory("bin")
            .File("bin/busybox", busybox, (UnixFileMode)0b111_101_101);
        foreach (string applet in Applets) first.Symlink("bin/" + applet, "busybox");
        first.Directory("etc")
            .File("etc/passwd", "root:x:0:0:root:/root:/bin/sh\napp:x:1000:1001:app:/home/app:/bin/sh\n")
            .File("etc/group", "root:x:0:\napp:x:1001:\n")
            .File("etc/removed", "this goes\n")
            .File("etc/kept", "kept\n")
            .Directory("etc/dir")
            .File("etc/dir/a", "a\n")
            .Directory("home/app")
            .Directory("tmp", (UnixFileMode)0b111_111_111 | UnixFileMode.StickyBit);
        var second = new TarBuilder()
            .Directory("etc")
            .File("etc/.wh.removed", "")
            .Directory("etc/dir")
            .File("etc/dir/.wh..wh..opq", "")
            .File("etc/dir/b", "b\n");
        return FakeImage.FromTars([first.ToArray(), second.ToArray()], new JsonObject
        {
            ["Env"] = new JsonArray("PATH=/bin", "FROM_IMAGE=image", "OVERRIDDEN=image"),
            ["Cmd"] = new JsonArray("sh"),
        });
    }
}
