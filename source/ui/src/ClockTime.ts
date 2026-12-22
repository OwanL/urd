export function formatClockTime(startedAt: string | null | undefined): string | null {
  const time = startedAt ? new Date(startedAt) : null;
  if (!time || Number.isNaN(time.getTime())) return null;
  return `${String(time.getHours()).padStart(2, "0")}:${String(time.getMinutes()).padStart(2, "0")}`;
}
