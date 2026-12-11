using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Urd.Backend.Tests.Tools;

internal sealed class BrowserLoopbackSite : IDisposable {
  private static readonly Lock portBinding = new();
  private readonly HttpListener listener = new();
  private readonly ConcurrentDictionary<string, (string Body, Func<Task>? BeforeResponse, string ContentType)> pages = new();
  private readonly ConcurrentDictionary<string, (string Name, byte[] Body)> attachments = new();
  private readonly Task serving;

  public BrowserLoopbackSite() {
    // Parallel fixtures cannot pick the same port between probing and starting the listener.
    lock (portBinding) {
      var probe = new TcpListener(IPAddress.Loopback, 0);
      probe.Start();
      int port = ((IPEndPoint)probe.LocalEndpoint).Port;
      probe.Stop();
      Base = new Uri($"http://127.0.0.1:{port}/");
      listener.Prefixes.Add(Base.GetLeftPart(UriPartial.Authority) + "/");
      listener.Start();
    }
    serving = ServeAsync();
  }

  public Uri Base { get; }

  public string Url(string path) => new Uri(Base, path.TrimStart('/')).AbsoluteUri;

  public void Add(string path, string body, Func<Task>? beforeResponse = null, string contentType = "text/html; charset=utf-8") =>
      pages[path] = (body, beforeResponse, contentType);

  public void AddAttachment(string path, string name, byte[] body) => attachments[path] = (name, body);

  private async Task ServeAsync() {
    while (listener.IsListening) {
      HttpListenerContext context;
      try {
        context = await listener.GetContextAsync().ConfigureAwait(false);
      } catch (HttpListenerException) when (!listener.IsListening) {
        break;
      }
      await RespondAsync(context).ConfigureAwait(false);
    }
  }

  private async Task RespondAsync(HttpListenerContext context) {
    try {
      string path = context.Request.Url!.AbsolutePath;
      if (attachments.TryGetValue(path, out (string Name, byte[] Body) attachment)) {
        context.Response.StatusCode = 200;
        context.Response.ContentType = "application/octet-stream";
        context.Response.ContentLength64 = attachment.Body.Length;
        context.Response.AddHeader("Content-Disposition", $"attachment; filename=\"{attachment.Name}\"");
        await context.Response.OutputStream.WriteAsync(attachment.Body).ConfigureAwait(false);
        return;
      }
      bool known = pages.TryGetValue(path, out var page);
      if (page.BeforeResponse is not null)
        await page.BeforeResponse().ConfigureAwait(false);
      byte[] body = Encoding.UTF8.GetBytes(known ? page.Body : "not found");
      context.Response.StatusCode = known ? 200 : 404;
      context.Response.ContentType = known ? page.ContentType : "text/plain; charset=utf-8";
      context.Response.ContentLength64 = body.Length;
      await context.Response.OutputStream.WriteAsync(body).ConfigureAwait(false);
    } finally {
      context.Response.Close();
    }
  }

  public void Dispose() {
    listener.Stop();
    listener.Close();
    GC.KeepAlive(serving);
  }
}
