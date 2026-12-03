import assert from "node:assert/strict";
import test from "node:test";
import { TranscriptSupportDigest } from "../../sessions/transcript/TranscriptSupportDigest.ts";

const encoder = new TextEncoder();

function digestInChunks(bytes: Uint8Array, chunkSize: number): string {
  const digest = new TranscriptSupportDigest();
  for (let offset = 0; offset < bytes.length; offset += chunkSize)
    digest.update(bytes.subarray(offset, Math.min(offset + chunkSize, bytes.length)));
  return digest.finish();
}

void test("matches SHA-256 known vectors across incremental chunk boundaries", () => {
  assert.equal(
    digestInChunks(new Uint8Array(), 7),
    "E3B0C44298FC1C149AFBF4C8996FB92427AE41E4649B934CA495991B7852B855",
  );
  assert.equal(
    digestInChunks(encoder.encode("abc"), 1),
    "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD",
  );
  assert.equal(
    digestInChunks(encoder.encode("abcdbcdecdefdefgefghfghighijhijkijkljklmklmnlmnomnopnopq"), 13),
    "248D6A61D20638B8E5C026930C3E6039A33CE45964FF2167F6ECEDD419DB06C1",
  );

  const millionAs = new Uint8Array(1000).fill(0x61);
  const digest = new TranscriptSupportDigest();
  for (let index = 0; index < 1000; index++) digest.update(millionAs);
  assert.equal(digest.finish(), "CDC76E5C9914FB9281A1C7E284D73E67F1809A48A497200E046D39CCC7112CD0");
});

void test("finish is stable and rejects further input", () => {
  const digest = new TranscriptSupportDigest();
  digest.update(encoder.encode("abc"));
  const result = digest.finish();
  assert.equal(digest.finish(), result);
  assert.throws(() => digest.update(encoder.encode("more")), /already finished/);
});
