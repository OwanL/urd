using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Urd.Backend.Tests.Tools;

internal sealed class BrowserLoopbackSite : IAsyncDisposable {
  private WebApplication? server;
  private Uri? origin;
  private readonly ConcurrentDictionary<string, (string Body, Func<Task>? BeforeResponse, string ContentType)> pages = new();
  private readonly ConcurrentDictionary<string, (string Name, byte[] Body)> attachments = new();

  public async Task StartAsync() {
    if (server is not null)
      throw new InvalidOperationException("The loopback site is already started.");
    WebApplicationBuilder builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
    builder.WebHost.UseKestrelCore().ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
    server = builder.Build();
    server.Run(RespondAsync);
    await server.StartAsync();
    IServerAddressesFeature addresses = server.Services.GetRequiredService<IServer>()
        .Features.Get<IServerAddressesFeature>() ?? throw new InvalidOperationException("The loopback site has no address.");
    origin = new Uri(addresses.Addresses.Single());
  }

  public string Url(string path) => new Uri(origin ?? throw new InvalidOperationException("The loopback site is not started."),
      path.TrimStart('/')).AbsoluteUri;

  public void Add(string path, string body, Func<Task>? beforeResponse = null, string contentType = "text/html; charset=utf-8") =>
      pages[path] = (body, beforeResponse, contentType);

  public void AddAttachment(string path, string name, byte[] body) => attachments[path] = (name, body);

  private async Task RespondAsync(HttpContext context) {
    string path = context.Request.Path.Value!;
    if (attachments.TryGetValue(path, out (string Name, byte[] Body) attachment)) {
      context.Response.StatusCode = StatusCodes.Status200OK;
      context.Response.ContentType = "application/octet-stream";
      context.Response.ContentLength = attachment.Body.Length;
      context.Response.Headers.ContentDisposition = $"attachment; filename=\"{attachment.Name}\"";
      await context.Response.Body.WriteAsync(attachment.Body, context.RequestAborted).ConfigureAwait(false);
      return;
    }
    bool known = pages.TryGetValue(path, out var page);
    if (page.BeforeResponse is not null)
      await page.BeforeResponse().ConfigureAwait(false);
    byte[] body = Encoding.UTF8.GetBytes(known ? page.Body : "not found");
    context.Response.StatusCode = known ? StatusCodes.Status200OK : StatusCodes.Status404NotFound;
    context.Response.ContentType = known ? page.ContentType : "text/plain; charset=utf-8";
    context.Response.ContentLength = body.Length;
    await context.Response.Body.WriteAsync(body, context.RequestAborted).ConfigureAwait(false);
  }

  public ValueTask DisposeAsync() => server?.DisposeAsync() ?? ValueTask.CompletedTask;
}
