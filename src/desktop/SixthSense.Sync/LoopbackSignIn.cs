using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace SixthSense.Sync;

/// <summary>
/// Hosted sign-in for desktop apps: listen on a random loopback port, open the web app with that port and a random
/// state, and wait for the web app (after the user confirms) to redirect to <c>http://127.0.0.1:port/callback</c>
/// with a freshly minted API key.
/// </summary>
public static class LoopbackSignIn
{
    public static async Task<string> SignInAsync(Uri server, string machineName, Action<Uri>? openBrowser = null, CancellationToken ct = default)
    {
        var state = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        using var listener = Listen(out var port);

        var url = new Uri(server, $"/?desktop_port={port}&desktop_state={state}&desktop_machine={Uri.EscapeDataString(machineName)}");
        (openBrowser ?? OpenBrowser)(url);

        while (true)
        {
            var context = await listener.GetContextAsync().WaitAsync(ct);
            var query = context.Request.QueryString;
            if (context.Request.Url?.AbsolutePath != "/callback" || query["state"] != state || query["key"] is not { Length: > 0 } key)
            {
                await RespondAsync(context, 400, "This sign-in link is not valid. Start again from the SixthSense app.");
                continue;
            }
            await RespondAsync(context, 200, "SixthSense is connected. You can close this tab.");
            return key;
        }
    }

    private static HttpListener Listen(out int port)
    {
        for (var attempt = 0; ; attempt++)
        {
            port = RandomNumberGenerator.GetInt32(49152, 65535);
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            try
            {
                listener.Start();
                return listener;
            }
            catch (HttpListenerException) when (attempt < 20)
            {
                listener.Close();
            }
        }
    }

    private static async Task RespondAsync(HttpListenerContext context, int status, string message)
    {
        var html = $"<!doctype html><meta charset=utf-8><title>SixthSense</title><body style=\"font-family:system-ui;padding:40px\"><p>{WebUtility.HtmlEncode(message)}</p>";
        var bytes = Encoding.UTF8.GetBytes(html);
        context.Response.StatusCode = status;
        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.OutputStream.WriteAsync(bytes);
        context.Response.Close();
    }

    public static void OpenBrowser(Uri url)
    {
        try { Process.Start(new ProcessStartInfo(url.ToString()) { UseShellExecute = true }); }
        catch { /* headless */ }
    }
}
