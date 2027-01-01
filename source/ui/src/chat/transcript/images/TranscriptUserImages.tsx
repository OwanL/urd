import { useContext } from "preact/hooks";
import { MessageEditingContext } from "../../message-editing/MessageEditingContext.ts";
import type { UserImage } from "../../../sessions/transcript/Messages.ts";
import { TranscriptImage } from "./TranscriptImage.tsx";
import type { ViewportActivity } from "../viewport/ViewportActivity.ts";

export function TranscriptUserImages({
  images,
  sessionId,
  viewport,
  submissionId,
  historyRevision,
}: {
  images: readonly UserImage[];
  sessionId: string;
  viewport: ViewportActivity;
  submissionId?: string;
  historyRevision?: number;
}) {
  const preview = useContext(MessageEditingContext)?.preview;
  const thumbnails =
    preview?.sessionId === sessionId &&
    preview.submissionId === submissionId &&
    preview.expectedHistoryRevision === historyRevision
      ? preview.thumbnails
      : null;
  return images.map((image) => (
    <TranscriptImage
      key={image.imageId}
      sessionId={sessionId}
      source={{ kind: "user", ...image }}
      thumbnail={thumbnails?.get(image.imageId)}
      viewport={viewport}
    />
  ));
}
