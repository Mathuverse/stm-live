namespace StmLive.Core.Hosting;

/// <summary>Docker HEALTHCHECK without curl in the image: `dotnet App.dll healthcheck [url]`.</summary>
public static class Healthcheck
{
    public static async Task<int> RunAsync(string url)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            using var res = await http.GetAsync(url);
            return res.IsSuccessStatusCode ? 0 : 1;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            return 1;
        }
    }
}
