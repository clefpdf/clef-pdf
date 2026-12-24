// Packs a font file as WOFF 1 for the tests. usage: node woff.mjs <font> <out.woff>
import { readFileSync, writeFileSync } from 'node:fs'
import { deflateSync } from 'node:zlib'

const font = readFileSync(process.argv[2])
const count = font.readUInt16BE(4)
const header = Buffer.alloc(44 + 20 * count)
const parts = [header]
let length = header.length, unpacked = 12 + 16 * count
for (let i = 0; i < count; i++) {
  const record = 12 + 16 * i, size = font.readUInt32BE(record + 12), start = font.readUInt32BE(record + 8)
  const table = font.subarray(start, start + size), packed = deflateSync(table)
  const data = packed.length < size ? packed : table
  const entry = 44 + 20 * i
  font.copy(header, entry, record, record + 4)
  header.writeUInt32BE(length, entry + 4)
  header.writeUInt32BE(data.length, entry + 8)
  header.writeUInt32BE(size, entry + 12)
  font.copy(header, entry + 16, record + 4, record + 8)
  parts.push(data, Buffer.alloc(-data.length & 3))
  length += (data.length + 3) & ~3
  unpacked += (size + 3) & ~3
}
header.write('wOFF', 'latin1')
font.copy(header, 4, 0, 4)
header.writeUInt32BE(length, 8)
header.writeUInt16BE(count, 12)
header.writeUInt32BE(unpacked, 16)
header.writeUInt16BE(1, 20)
writeFileSync(process.argv[3], Buffer.concat(parts))
