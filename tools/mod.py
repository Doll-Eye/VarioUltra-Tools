import struct,sys
from capstone import *
img=open(sys.argv[1],'rb').read(); START=0x80200000
name=sys.argv[2]
toc=[l.split() for l in open(sys.argv[3]) if l.startswith('M ')]
ent=[t for t in toc if t[1]==name][0]
e32=int(ent[3],16);o32=int(ent[4],16)
def rd(va,n): return img[va-START:va-START+n]
objcnt,flags,entry,vbase=struct.unpack('<HHII',rd(e32,12))
units=struct.unpack('<18I',rd(e32+0x24,72))
mem={}
secs=[]
for i in range(objcnt):
    vsize,rva,psize,dataptr,real,fl=struct.unpack('<6I',rd(o32+24*i,24))
    data=rd(dataptr,psize) if psize else b''
    secs.append((vbase+rva,vsize,real,fl,data))
    print('sec',hex(vbase+rva),hex(vsize),'real',hex(real),hex(fl),len(data),file=sys.stderr)
print('entry',hex(vbase+entry),'imp',hex(units[2]),hex(units[3]),file=sys.stderr)
def getb(a,n):
    for base,vs,real,fl,data in secs:
        for b in (base,real):
            if b<=a<b+len(data): return data[a-b:a-b+n]
    return None
def s_at(a):
    b=getb(a,200)
    if not b: return None
    if len(b)>3 and b[1]==0 and 32<=b[0]<127:
        try:
            u=b.decode('utf-16le','ignore').split('\0')[0]
            if len(u)>=3: return 'W"'+u+'"'
        except: pass
    if 32<=b[0]<127:
        s=b.split(b'\0')[0]
        if len(s)>=4 and all(32<=c<127 for c in s): return '"'+s.decode()+'"'
    return None
md=Cs(CS_ARCH_ARM,CS_MODE_ARM); md.skipdata=True
for base,vs,real,fl,data in secs:
    if not fl&0x20000000: continue
    for ins in md.disasm(data,base):
        c=''
        if ins.mnemonic.startswith('ldr') and '[pc,' in ins.op_str:
            off=int(ins.op_str.split('#')[-1].rstrip(']'),16) if '#' in ins.op_str else 0
            lit=ins.address+8+off; v=getb(lit,4)
            if v:
                val=struct.unpack('<I',v)[0]; s=s_at(val)
                c='  ; =%#x %s'%(val,s or '')
        print('%08x: %-8s %s%s'%(ins.address,ins.mnemonic,ins.op_str,c))
