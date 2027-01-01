using System.Text.Json;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

public sealed class BrowserGraphicsTests {
  [Theory]
  [InlineData("disabled_software", "unavailable_software", "ANGLE (Google, Vulkan, SwiftShader Device)", true, true)]
  [InlineData("disabled_software", "enabled", "ANGLE (NVIDIA)", true, false)]
  [InlineData("enabled", "enabled", "Mesa llvmpipe (LLVM)", false, true)]
  [InlineData("enabled", "unavailable_software", "", false, true)]
  public void ReportsOnlySoftwarePaths(string compositing, string webgl, string renderer, bool softwareCompositing, bool softwareWebGL) {
    JsonElement info = JsonSerializer.SerializeToElement(new {
      commandLine = "private",
      gpu = new { featureStatus = new { gpu_compositing = compositing, webgl }, auxAttributes = new { glRenderer = renderer } }
    });
    Assert.Equal(new BrowserSoftwareRendering(softwareCompositing, softwareWebGL), BrowserGraphics.Fallback(info));
  }

  [Theory]
  [InlineData("{}")]
  [InlineData("""{"gpu":null}""")]
  [InlineData("""{"gpu":{"featureStatus":{"gpu_compositing":"enabled","webgl":"enabled","video_decode":"disabled_software"}}}""")]
  public void MissingInformationAndUnrelatedFeaturesAreNotFallbacks(string json) {
    using var info = JsonDocument.Parse(json);
    Assert.Null(BrowserGraphics.Fallback(info.RootElement));
  }
}
