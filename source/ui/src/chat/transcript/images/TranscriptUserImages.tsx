import type { UserImage } from "../../../sessions/transcript/Messages.ts";
import { TranscriptImage } from "./TranscriptImage.tsx";
import type { ViewportActivity } from "../viewport/ViewportActivity.ts";

export function TranscriptUserImages({
  images,
  sessionId,
  viewport,
}: {
  images: readonly UserImage[];
  sessionId: string;
  viewport: ViewportActivity;
}) {
  if (!images.length) return null;
  return (
    <div class="message message-user transcript-user-images">
      {images.map((image) => (
        <TranscriptImage
          key={image.imageId}
          sessionId={sessionId}
          source={{ kind: "user", ...image }}
          viewport={viewport}
        />
      ))}
    </div>
  );
}
