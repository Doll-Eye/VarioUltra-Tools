import struct,sys
img=open(sys.argv[1],'rb').read(); START=0x80200000
toc=[l.split() for l in open(sys.argv[3]) if l.startswith('M ')]
ent=[t for t in toc if t[1]==sys.argv[2]][0]
e32=int(ent[3],16);o32=int(ent[4],16)
def rd(va,n): return img[va-START:va-START+n]
objcnt,flags,entry,vbase=struct.unpack('<HHII',rd(e32,12))
secs=[]
for i in range(objcnt):
    vsize,rva,psize,dataptr,real,fl=struct.unpack('<6I',rd(o32+24*i,24))
    secs.append((vbase+rva,rd(dataptr,psize) if psize else b''))
for a in sys.argv[4:]:
    a=int(a,16)
    for b,d in secs:
        if b<=a<b+len(d): x=d[a-b:a-b+64]; print(hex(a),x.hex(),repr(x.decode('utf-16le','replace').split('\0')[0]))
