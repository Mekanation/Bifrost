namespace Bifrost.Core.Patching
{
    public interface IPatchSource
    {
        /// <summary>
        /// Returns the named file from the release, or throws. Never returns more than maxBytes.
        /// </summary>
        byte[] Get(string fileName, int maxBytes);
    }

    /// <summary>
    /// Downloads release files over HTTPS. Plain HTTP is only accepted for a server on this computer.
    /// </summary>
    public sealed class HttpPatchSource : IPatchSource
    {
        private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(20) };

        private readonly Uri _baseUri;

        private HttpPatchSource(Uri baseUri)
        {
            _baseUri = baseUri;
        }

        public static HttpPatchSource Create(string url)
        {
            if (url.EndsWith('/') == false)
                url += '/';

            if (Uri.TryCreate(url, UriKind.Absolute, out Uri uri) == false)
                return null;

            bool allowed = uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback);
            return allowed ? new HttpPatchSource(uri) : null;
        }

        public byte[] Get(string fileName, int maxBytes)
        {
            return GetAsync(fileName, maxBytes).GetAwaiter().GetResult();
        }

        private async Task<byte[]> GetAsync(string fileName, int maxBytes)
        {
            // One limit for the whole transfer, so a stalled server cannot hang the Play button
            using CancellationTokenSource cancel = new(TimeSpan.FromMinutes(2));

            using HttpResponseMessage response = await Client.GetAsync(new Uri(_baseUri, fileName),
                HttpCompletionOption.ResponseHeadersRead, cancel.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            using Stream stream = await response.Content.ReadAsStreamAsync(cancel.Token).ConfigureAwait(false);
            using MemoryStream output = new();
            byte[] buffer = new byte[81920];
            int read;

            while ((read = await stream.ReadAsync(buffer, cancel.Token).ConfigureAwait(false)) > 0)
            {
                output.Write(buffer, 0, read);
                if (output.Length > maxBytes)
                    throw new IOException($"Download of {fileName} was too large.");
            }

            return output.ToArray();
        }
    }
}
