const roundConstants = new Uint32Array([
  0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5,
  0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
  0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
  0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
  0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85,
  0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
  0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
  0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2,
]);

const initialState = new Uint32Array([
  0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a, 0x510e527f, 0x9b05688c, 0x1f83d9ab, 0x5be0cd19,
]);

// Incremental SHA-256 for hosts where Web Crypto is unavailable or disallowed.
export class TranscriptSupportDigest {
  private readonly state = initialState.slice();
  private readonly buffer = new Uint8Array(64);
  private readonly schedule = new Uint32Array(64);
  private bufferedBytes = 0;
  private byteCountLow = 0;
  private byteCountHigh = 0;
  private result: string | null = null;

  update(bytes: Uint8Array): void {
    if (this.result !== null) throw new Error("The digest is already finished.");

    const previousLow = this.byteCountLow;
    this.byteCountLow = (this.byteCountLow + bytes.length) >>> 0;
    if (this.byteCountLow < previousLow) this.byteCountHigh = (this.byteCountHigh + 1) >>> 0;
    this.byteCountHigh = (this.byteCountHigh + Math.floor(bytes.length / 0x100000000)) >>> 0;

    let offset = 0;
    while (offset < bytes.length) {
      const count = Math.min(64 - this.bufferedBytes, bytes.length - offset);
      this.buffer.set(bytes.subarray(offset, offset + count), this.bufferedBytes);
      this.bufferedBytes += count;
      offset += count;
      if (this.bufferedBytes === 64) {
        this.compress(this.buffer);
        this.bufferedBytes = 0;
      }
    }
  }

  finish(): string {
    if (this.result !== null) return this.result;

    const bitCountLow = (this.byteCountLow << 3) >>> 0;
    const bitCountHigh = ((this.byteCountHigh << 3) | (this.byteCountLow >>> 29)) >>> 0;
    this.buffer[this.bufferedBytes++] = 0x80;
    if (this.bufferedBytes > 56) {
      this.buffer.fill(0, this.bufferedBytes);
      this.compress(this.buffer);
      this.bufferedBytes = 0;
    }
    this.buffer.fill(0, this.bufferedBytes, 56);
    this.buffer[56] = bitCountHigh >>> 24;
    this.buffer[57] = bitCountHigh >>> 16;
    this.buffer[58] = bitCountHigh >>> 8;
    this.buffer[59] = bitCountHigh;
    this.buffer[60] = bitCountLow >>> 24;
    this.buffer[61] = bitCountLow >>> 16;
    this.buffer[62] = bitCountLow >>> 8;
    this.buffer[63] = bitCountLow;
    this.compress(this.buffer);

    this.result = [...this.state]
      .map((word) => word.toString(16).padStart(8, "0"))
      .join("")
      .toUpperCase();
    return this.result;
  }

  private compress(block: Uint8Array): void {
    const words = this.schedule;
    for (let index = 0; index < 16; index++) {
      const offset = index * 4;
      words[index] =
        ((block[offset]! << 24) |
          (block[offset + 1]! << 16) |
          (block[offset + 2]! << 8) |
          block[offset + 3]!) >>>
        0;
    }
    for (let index = 16; index < 64; index++) {
      const prior = words[index - 15]!;
      const sigma0 = rotateRight(prior, 7) ^ rotateRight(prior, 18) ^ (prior >>> 3);
      const earlier = words[index - 2]!;
      const sigma1 = rotateRight(earlier, 17) ^ rotateRight(earlier, 19) ^ (earlier >>> 10);
      words[index] = (words[index - 16]! + sigma0 + words[index - 7]! + sigma1) >>> 0;
    }

    let a = this.state[0]!;
    let b = this.state[1]!;
    let c = this.state[2]!;
    let d = this.state[3]!;
    let e = this.state[4]!;
    let f = this.state[5]!;
    let g = this.state[6]!;
    let h = this.state[7]!;

    for (let index = 0; index < 64; index++) {
      const sum1 = rotateRight(e, 6) ^ rotateRight(e, 11) ^ rotateRight(e, 25);
      const choose = (e & f) ^ (~e & g);
      const temporary1 = (h + sum1 + choose + roundConstants[index]! + words[index]!) >>> 0;
      const sum0 = rotateRight(a, 2) ^ rotateRight(a, 13) ^ rotateRight(a, 22);
      const majority = (a & b) ^ (a & c) ^ (b & c);
      const temporary2 = (sum0 + majority) >>> 0;
      h = g;
      g = f;
      f = e;
      e = (d + temporary1) >>> 0;
      d = c;
      c = b;
      b = a;
      a = (temporary1 + temporary2) >>> 0;
    }

    this.state[0] = (this.state[0]! + a) >>> 0;
    this.state[1] = (this.state[1]! + b) >>> 0;
    this.state[2] = (this.state[2]! + c) >>> 0;
    this.state[3] = (this.state[3]! + d) >>> 0;
    this.state[4] = (this.state[4]! + e) >>> 0;
    this.state[5] = (this.state[5]! + f) >>> 0;
    this.state[6] = (this.state[6]! + g) >>> 0;
    this.state[7] = (this.state[7]! + h) >>> 0;
  }
}

function rotateRight(value: number, bits: number): number {
  return (value >>> bits) | (value << (32 - bits));
}
