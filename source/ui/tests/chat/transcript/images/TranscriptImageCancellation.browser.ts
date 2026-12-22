import test from "node:test";
import { viteBrowserFixture } from "../../../support/ViteBrowserFixture.ts";

const browser = viteBrowserFixture("TranscriptImageParityFixture");

void test("scrolling away during decode does not stall subsequent transcript images", async (t) => {
  const page = await browser.newPage(t);
  page.setDefaultTimeout(5_000);
  await page.addInitScript(() => {
    const read = Response.prototype.blob;
    Response.prototype.blob = async function () {
      Response.prototype.blob = read;
      const blob = await read.call(this);
      // Deliver the bytes just before the scroll frame releases the decoding image.
      return new Promise<Blob>((resolve) => {
        requestAnimationFrame(() => resolve(blob));
        document.querySelector("#viewport")!.scrollTop = 800;
      });
    };
  });
  const png = await page.evaluate(() => {
    const canvas = document.createElement("canvas");
    canvas.width = 40;
    canvas.height = 20;
    return canvas.toDataURL().split(",")[1]!;
  });
  await page.route("**/api/sessions/session/**", (route) =>
    route.fulfill({ contentType: "image/png", body: Buffer.from(png, "base64") }),
  );
  await page.goto(await browser.url());
  await page.getByAltText("Pasted").waitFor();
  await page.locator("#viewport").evaluate((root) => (root.scrollTop = 0));
  await page.getByAltText("Managed").waitFor();
});
