using System.Security.Cryptography;
using Rulidot.Devices;

namespace Rulidot.Test;

public class DistroImagesTests
{
    private sealed class Release : HttpMessageHandler
    {
        public readonly TaskCompletionSource DownloadStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _downloads;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            byte[] image = new byte[1024];
            if (request.RequestUri!.AbsolutePath == "/distros.json")
            {
                string hash = Convert.ToHexStringLower(SHA256.HashData(image));
                return new HttpResponseMessage
                {
                    Content = new StringContent($$"""{"distros":[{"name":"test","file":"test.erofs","size":1024,"sha256":"{{hash}}","image":"test"}]}"""),
                };
            }
            Assert.Equal("/test.erofs", request.RequestUri.AbsolutePath);
            if (Interlocked.Increment(ref _downloads) == 1)
            {
                DownloadStarted.SetResult();
                await Resume.Task.WaitAsync(cancellationToken);
            }
            return new HttpResponseMessage { Content = new ByteArrayContent(image) };
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateDownloadReusesAMountedImageButReplacesACorruptOne(bool corrupt)
    {
        var token = TestContext.Current.CancellationToken;
        var cache = Directory.CreateTempSubdirectory("rulidot-distros-");
        var release = new Release();
        using var client = new HttpClient(release);
        var options = new DistroFetchOptions { CacheDirectory = cache.FullName, HttpClient = client, ReleaseUrl = "https://example.invalid/" };
        var late = DistroImages.FetchAsync("test", options, token);
        try
        {
            await release.DownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            string path = await DistroImages.FetchAsync("test", options, token);
            if (corrupt) File.WriteAllBytes(path, new byte[512]);
            // A replacement on Unix would succeed even while mounted. Detect it by its timestamp.
            File.SetLastWriteTimeUtc(path, DateTime.UnixEpoch);
            using var device = corrupt ? null : new FileBlockDevice(path, readOnly: true);
            release.Resume.SetResult();
            Assert.Equal(path, await late);
            Assert.Equal(new byte[1024], File.ReadAllBytes(path));
            if (!corrupt) Assert.Equal(DateTime.UnixEpoch, File.GetLastWriteTimeUtc(path));
            Assert.Empty(cache.GetFiles("*.part", SearchOption.AllDirectories));
        }
        finally
        {
            release.Resume.TrySetCanceled(token);
            cache.Delete(recursive: true);
        }
    }
}
