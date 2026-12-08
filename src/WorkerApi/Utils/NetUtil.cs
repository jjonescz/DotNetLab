using System.Text.Encodings.Web;

namespace DotNetLab;

public static class NetUtil
{
    /// <summary>
    /// Adds the <c>User-Agent</c> header required by some APIs, except in the browser.
    /// </summary>
    /// <remarks>
    /// In the browser, the browser's own User-Agent is sent instead.
    /// Moreover, some browsers (e.g., Firefox) actually send the custom header,
    /// which makes requests non-simple and triggers CORS preflights,
    /// and some servers (e.g., raw.githubusercontent.com) reject those
    /// (see https://github.com/jjonescz/DotNetLab/issues/199).
    /// </remarks>
    public static HttpClient WithDefaultUserAgent(this HttpClient client)
    {
        if (!OperatingSystem.IsBrowser())
        {
            client.DefaultRequestHeaders.Add("User-Agent", "DotNetLab");
        }

        return client;
    }

    public static Uri WithCorsProxy(this Uri uri)
    {
        if (!OperatingSystem.IsBrowser())
        {
            return uri;
        }

        return uri.ToString().WithCorsProxy();
    }

    public static Uri WithCorsProxy(this string uri)
    {
        if (!OperatingSystem.IsBrowser())
        {
            return new(uri);
        }

        return new Uri("https://cloudflare-cors-anywhere.knowpicker.workers.dev/?" +
            UrlEncoder.Default.Encode(uri));
    }
}
