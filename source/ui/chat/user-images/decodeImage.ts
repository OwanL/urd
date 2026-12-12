export async function decodeImage(url: string) {
  const image = new Image();
  image.src = url;
  // Clearing src during decode can leave Chromium's promise pending forever.
  // Let it settle before the caller checks for cancellation and frees the slot.
  await image.decode();
  return image;
}
