using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Rulidot.Containers.Store;

/// <summary>
/// A JSON file of the store that the engine's processes share: read without a lock (it is replaced whole, never
/// written in place), changed under a lock file next to it (<c>NAME.lock</c>, held open with no sharing, which other
/// processes cannot open meanwhile).
/// </summary>
internal sealed class StoreFile<T>(string path, JsonTypeInfo<T> type) where T : class, new()
{
    private readonly SemaphoreSlim _local = new(1, 1);

    public string Path { get; } = path;

    public T Read()
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return JsonSerializer.Deserialize(stream, type) ?? new T();
            }
            catch (FileNotFoundException)
            {
                return new T();
            }
            catch (DirectoryNotFoundException)
            {
                return new T();
            }
            catch (IOException) when (attempt < 20)
            {
                // Windows: the file is being replaced
                Thread.Sleep(25);
            }
        }
    }

    /// <summary>Changes the file under its lock: <paramref name="change"/> gets the current content and changes it.</summary>
    public async Task<TResult> UpdateAsync<TResult>(Func<T, TResult> change, CancellationToken cancellationToken = default)
    {
        await _local.WaitAsync(cancellationToken);
        try
        {
            using var held = await AcquireAsync(cancellationToken);
            T value = Read();
            TResult result = change(value);
            await WriteAsync(value, cancellationToken);
            return result;
        }
        finally
        {
            _local.Release();
        }
    }

    private async Task WriteAsync(T value, CancellationToken cancellationToken)
    {
        string temp = $"{Path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await JsonSerializer.SerializeAsync(stream, value, type, cancellationToken);
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(temp, Path, overwrite: true);
                    return;
                }
                catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows() && attempt < 20 && File.Exists(Path))
                {
                    // A reader can briefly prevent replacement. Retry the rename under the same lock.
                    await Task.Delay(25, cancellationToken);
                }
            }
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
    }

    private async Task<FileStream> AcquireAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        var deadline = DateTime.UtcNow.AddMinutes(1);
        while (true)
        {
            try
            {
                return new FileStream(Path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(20, cancellationToken);
            }
        }
    }
}
