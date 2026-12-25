import { useEffect, useRef, useState } from "preact/hooks";
import { IconButton } from "../controls/IconButton.tsx";
import { Popover } from "../controls/Popover.tsx";

export function LanAddress({ origin }: { origin: string }) {
  const anchor = useRef<HTMLButtonElement>(null);
  const [open, setOpen] = useState(false);
  const [copyState, setCopyState] = useState<"idle" | "copied" | "failed">("idle");

  useEffect(() => {
    if (copyState !== "copied") return;
    const timer = setTimeout(() => setCopyState("idle"), 1800);
    return () => clearTimeout(timer);
  }, [copyState]);

  const copy = async () => {
    try {
      await navigator.clipboard.writeText(origin);
      setCopyState("copied");
    } catch {
      setCopyState("failed");
    }
  };

  const copied = copyState === "copied";
  return (
    <>
      <code>{origin}</code>
      <IconButton
        icon={copied ? "check" : "copy"}
        label={copied ? `Copied ${origin}` : `Copy ${origin}`}
        hint={copied ? "Copied" : "Copy address"}
        onClick={() => void copy()}
      />
      <IconButton
        buttonRef={anchor}
        icon="qr-code"
        label={`Show QR code for ${origin}`}
        hint="Show QR code"
        placement="beside"
        aria-haspopup="dialog"
        aria-expanded={open}
        onClick={() => setOpen(!open)}
      />
      {open && (
        <Popover
          anchor={anchor}
          class="lan-address-qr"
          label="LAN sharing QR code"
          placement="beside"
          onClose={() => setOpen(false)}
        >
          <AddressQrCode origin={origin} />
          <code>{origin}</code>
        </Popover>
      )}
      {copyState === "failed" && (
        <p class="lan-hosting-error" role="alert">
          Could not copy the address.
        </p>
      )}
    </>
  );
}

function AddressQrCode({ origin }: { origin: string }) {
  const [image, setImage] = useState<string | null>(null);
  useEffect(() => {
    let closed = false;
    void import("qr")
      .then(({ default: encode }) => {
        if (!closed) setImage(encode(origin, "data-url", { border: 4, scale: 6 }));
      })
      .catch(() => {
        if (!closed) setImage("");
      });
    return () => {
      closed = true;
    };
  }, [origin]);
  if (image === null) return <p role="status">Loading QR code…</p>;
  if (!image) return <p role="alert">Could not generate QR code.</p>;
  return <img src={image} alt={`QR code for ${origin}`} />;
}
