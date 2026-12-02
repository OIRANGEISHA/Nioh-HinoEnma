"""Generate and independently replay the portable Beta 6.3 animation asset differences.

The original and modified entry files are build inputs only. The embedded data
consists of instructions to reuse bytes from the user's corresponding originals,
plus changed bytes where no matching substring exists. Both directions work
offline without including a complete game asset.
"""
import argparse
from collections import Counter
from contextlib import ExitStack
from hashlib import sha256
import gzip
import io
import json
from pathlib import Path
import struct

HERE = Path(__file__).resolve().parent
FILES = ('archive_01.lnk', 'load_inf_01.bin')
REGIONS = (
    (0, 123752, 16, 'archive motion lengths'),
    (0, 2951712768, 4129264, 'model 275'),
    (0, 18088325120, 6035856, 'motion 3866 with adjacent padding'),
    (1, 46400, 4, 'load table motion length'),
)
ORIGINAL = ('57fbecf48ccc12d05593d38185c3770fa7a22d50b0704b766c0a2ced86bad954',
            '6a570de6f032bd3184c194be47e753785988c3858c1770d6750d539a179756e2')
PATCHED = ('f34edd0f0b57852c427ebe3d5250bf222938698122323d061030a8a502c48f8d',
           '566c702621f8602d228080b5f868f43ec4e438cae118e51491d985b07884782b')
FILE_SIZES = (18307411968, 52204)
ASSETS = ('hino-model-entry275.packed','hino-private-3866-remapped.G2A_PACK')
ASSET_HASHES = ('c85b1651ab4e9fe8ee65aa52d651fec026a10e8f894bee20209bc718473d67e3',
                'a03d5a1df32bb2105c52f6fb7cbf7156c4b92deedc6cd2966998843021137f7b')
prefix = struct.Struct('<8sii')
region_header = struct.Struct('<Bqi32s32s')
int32 = struct.Struct('<i')
copy = struct.Struct('<Bii')
literal = struct.Struct('<Bi')
MAGIC = b'HNWING63'


def match_span(left, start, right, other, minimum):
    """Longest common prefix after 'minimum' bytes already match."""
    maximum = min(len(left)-start, len(right)-other)
    good = minimum
    step = 32
    while good < maximum:
        advance = min(step, maximum-good)
        if left[start+good:start+good+advance] != right[other+good:other+good+advance]:
            lo,hi = 0,advance
            while lo+1 < hi:
                mid = (lo+hi)//2
                if left[start+good:start+good+mid] == right[other+good:other+good+mid]:
                    lo = mid
                else:
                    hi = mid
            return good+lo
        good += advance
        step *= 2
    return good


def encode(source, target):
    key_size = 8
    step = 8
    anchors = {}
    for start in range(0, len(source)-key_size+1, step):
        key = source[start:start+key_size]
        previous = anchors.get(key)
        if previous is None:
            anchors[key] = start
        elif isinstance(previous,int):
            anchors[key] = [previous,start]
        elif len(previous) < 12:
            previous.append(start)
    stream = io.BytesIO()
    stats = Counter()
    i = mark = shift = 0

    def put(data):
        stream.write(literal.pack(1,len(data)))
        stream.write(data)
        stats['literal_ops'] += 1
        stats['literal_bytes'] += len(data)
        stats['largest_literal'] = max(stats.get('largest_literal',0),len(data))

    while i+key_size <= len(target):
        key = target[i:i+key_size]
        offsets = anchors.get(key)
        if offsets is None:
            candidates = []
        elif isinstance(offsets,int):
            candidates = [offsets]
        else:
            candidates = offsets.copy()
        for likely in (i, i+shift):
            if 0 <= likely <= len(source)-key_size and source[likely:likely+key_size] == key and likely not in candidates:
                candidates.insert(0,likely)
        if not candidates:
            i += 1
            continue
        length, pos = max(((match_span(target,i,source,p,key_size),p) for p in candidates),
                          key=lambda pair: pair[0])
        while i > mark and pos and target[i-1] == source[pos-1]:
            i -= 1
            pos -= 1
            length += 1
        if mark < i:
            put(target[mark:i])
        stream.write(copy.pack(0,pos,length))
        stats['copy_ops'] += 1
        stats['copy_bytes'] += length
        shift = pos-i
        i += length
        mark = i
    if mark < len(target):
        put(target[mark:])
    result = int32.pack(stats['literal_ops']+stats['copy_ops'])+stream.getvalue()
    return result, dict(stats)


def read_exact(stream, size):
    if size < 0:
        raise ValueError('Negative size')
    data = stream.read(size)
    if len(data) != size:
        raise ValueError('Truncated delta')
    return data


def replay(stream, src, expected_hash):
    operations, = int32.unpack(read_exact(stream,4))
    assert 0 < operations <= len(src)
    result = bytearray()
    for _ in range(operations):
        kind = read_exact(stream,1)
        if kind == b'\0':
            at,size = struct.unpack('<ii',read_exact(stream,8))
            assert 0 <= at < len(src) and 0 < size <= len(src)-at
            result.extend(src[at:at+size])
        elif kind == b'\1':
            size, = int32.unpack(read_exact(stream,4))
            assert 0 < size <= len(src)-len(result)
            result.extend(read_exact(stream,size))
        else:
            raise ValueError('Unknown operation')
        assert len(result) <= len(src)
    assert len(result) == len(src) and sha256(result).digest() == expected_hash
    return bytes(result)


def verify_blob(blob, sources, targets):
    stream = io.BytesIO(gzip.decompress(blob))
    assert prefix.unpack(read_exact(stream,prefix.size)) == (MAGIC,1,len(REGIONS))
    recovered = []
    for (file_no,offset,size,_),src,target in zip(REGIONS,sources,targets):
        got = region_header.unpack(read_exact(stream,region_header.size))
        assert got == (file_no,offset,size,sha256(src).digest(),sha256(target).digest())
        applied = replay(stream,src,got[4])
        restored = replay(stream,applied,got[3])
        assert applied == target and restored == src
        recovered.append((applied,restored))
    assert stream.read(1) == b''
    return recovered


def verify_files(handles, recovered):
    per_file = []
    for idx,stream in enumerate(handles):
        stream.seek(0,2)
        assert stream.tell() == FILE_SIZES[idx]
        stream.seek(0)
        original = sha256()
        patched = sha256()
        cursor = 0
        regions = [(begin, recovered[n]) for n,(fid,begin,_,_) in enumerate(REGIONS) if fid == idx]
        for begin,(apply,restore) in regions+[(FILE_SIZES[idx],(b'',b''))]:
            assert begin >= cursor
            while cursor < begin:
                data = read_exact(stream,min(begin-cursor,8<<20))
                original.update(data)
                patched.update(data)
                cursor += len(data)
            assert read_exact(stream,len(restore)) == restore
            original.update(restore)
            patched.update(apply)
            cursor += len(restore)
        assert original.hexdigest() == ORIGINAL[idx] and patched.hexdigest() == PATCHED[idx]
        per_file.append(dict(file=FILES[idx],length=FILE_SIZES[idx],original_sha256=original.hexdigest(),
                             applied_sha256=patched.hexdigest(),restored_sha256=original.hexdigest()))
    return per_file


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument('--original-dir',type=Path,required=True)
    cli.add_argument('--tested-assets',type=Path,required=True)
    cli.add_argument('--output',type=Path,default=HERE/'data')
    args = cli.parse_args()
    assert REGIONS[3][1] == 8+12*3866
    with ExitStack() as stack:
        streams = [stack.enter_context((args.original_dir/name).open('rb')) for name in FILES]
        sources = []
        for fid,offset,size,_ in REGIONS:
            streams[fid].seek(offset)
            sources.append(read_exact(streams[fid],size))
        assert sources[0] == struct.pack('<QQ',6035760,6035760)
        assert sources[3] == struct.pack('<I',6035760)
        assert sources[2][-96:] == bytes(96)
        assets = [(args.tested_assets/name).read_bytes() for name in ASSETS]
        assert tuple(sha256(x).hexdigest() for x in assets) == ASSET_HASHES
        targets = [struct.pack('<QQ',6035856,6035856),*assets,struct.pack('<I',6035856)]
        payload = io.BytesIO()
        payload.write(prefix.pack(MAGIC,1,len(REGIONS)))
        records = []
        for (fid,offset,size,name),src,dst in zip(REGIONS,sources,targets):
            assert size == len(src) == len(dst)
            payload.write(region_header.pack(fid,offset,size,sha256(src).digest(),sha256(dst).digest()))
            directions = []
            for a,b in ((src,dst),(dst,src)):
                instructions,stats = encode(a,b)
                payload.write(instructions)
                if size > 100:
                    assert stats['literal_bytes'] < size//10 and stats['largest_literal'] < 2048, (name,stats)
                directions.append(stats)
            records.append(dict(file=FILES[fid],offset=offset,length=size,name=name,
                                original_sha256=sha256(src).hexdigest(),patched_sha256=sha256(dst).hexdigest(),
                                forward=directions[0],reverse=directions[1]))
        zipped = gzip.compress(payload.getvalue(),compresslevel=9,mtime=0)
        replayed = verify_blob(zipped,sources,targets)
        files = verify_files(streams,replayed)
    args.output.mkdir(parents=True,exist_ok=True)
    out = args.output/'wing63.bin.gz'
    out.write_bytes(zipped)
    assert out.read_bytes() == zipped
    report = dict(format='HNWING63-1',data='wing63.bin.gz',sha256=sha256(zipped).hexdigest(),
                  bytes=len(zipped),uncompressed_bytes=len(payload.getbuffer()),regions=records,files=files)
    (args.output/'wing63-manifest.json').write_text(json.dumps(report,indent=2)+'\n',encoding='utf-8')
    print(json.dumps(dict(bytes=len(zipped),sha256=report['sha256'],literal_totals=[
        (r['forward']['literal_bytes'],r['reverse']['literal_bytes']) for r in records])),flush=True)


if __name__ == '__main__':
    main()
