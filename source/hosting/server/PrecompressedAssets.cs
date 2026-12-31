using System.Text.RegularExpressions;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;

namespace Urd.Server;

// Keep the original request path for MIME lookup, but let StaticFileMiddleware handle
// lengths, validators, ranges and sendfile against the selected representation.
internal sealed partial class PrecompressedAssets(IFileProvider files, string suffix) : IFileProvider {
  internal static void UseStaticFiles(WebApplication app) {
    foreach (var (encoding, extension) in new[] { ("br", ".br"), ("gzip", ".gz") }) {
      app.UseWhen(context => Matches(context.Request.Path)
          && ServerResponseCompression.PreferredEncoding(context.Request) == encoding,
          branch => branch.UseStaticFiles(new StaticFileOptions {
            FileProvider = new PrecompressedAssets(app.Environment.WebRootFileProvider, extension),
            OnPrepareResponse = context => Prepare(context, encoding)
          }));
    }
    app.UseStaticFiles(new StaticFileOptions { OnPrepareResponse = context => Prepare(context) });
  }

  private static void Prepare(StaticFileResponseContext context, string? encoding = null) {
    var path = context.Context.Request.Path;
    var headers = context.Context.Response.Headers;
    headers.CacheControl = path.StartsWithSegments("/assets") ? "public, max-age=31536000, immutable" : "no-store";
    headers["X-Content-Type-Options"] = "nosniff";
    if (Matches(path))
      headers.Vary = "Accept-Encoding";
    if (encoding != null)
      headers.ContentEncoding = encoding;
  }

  [GeneratedRegex(@"\A/assets/[^/]+-[A-Za-z0-9_-]{8}\.(?:js|css)\z")]
  private static partial Regex ViteBundle();

  internal static bool Matches(PathString path) => path.HasValue && ViteBundle().IsMatch(path.Value);

  public IFileInfo GetFileInfo(string subpath) {
    var original = files.GetFileInfo(subpath);
    return original.Exists && !original.IsDirectory ? files.GetFileInfo(subpath + suffix) : new NotFoundFileInfo(subpath);
  }

  public IDirectoryContents GetDirectoryContents(string subpath) => NotFoundDirectoryContents.Singleton;
  public IChangeToken Watch(string filter) => files.Watch(filter);
}
