import struct,sys,re
d=open(sys.argv[1],'rb').read()
assert d[:7]==b'B000FF\n'
start,length=struct.unpack_from('<II',d,7)
img=bytearray(length); p=15
while p<len(d):
    a,l,c=struct.unpack_from('<III',d,p); p+=12
    if a==0: break
    img[a-start:a-start+l]=d[p:p+l]; p+=l
open(sys.argv[2],'wb').write(img)
print(hex(start),hex(length))
def rd(va,n): return img[va-start:va-start+n]
def u32(va): return struct.unpack('<I',rd(va,4))[0]
def cstr(va):
    b=img[va-start:img.index(b'\0',va-start)]; return b.decode('latin1')
# find all ROMHDR via ECEC
for m in re.finditer(b'ECEC',img):
    rh=struct.unpack_from('<I',img,m.start()+4)[0]
    if not (start<=rh<start+length): continue
    f=struct.unpack('<17I2H3I',rd(rh,0x54))
    nummods,numfiles=f[4],f[12]
    print('ROMHDR',hex(rh),'mods',nummods,'files',numfiles)
    t=rh+0x54
    for i in range(nummods):
        attr,lo,hi,size,name,e32,o32,load=struct.unpack('<8I',rd(t+32*i,32))
        print('M',cstr(name),hex(size),hex(e32),hex(o32),hex(load))
    f0=t+32*nummods
    for i in range(numfiles):
        attr,lo,hi,real,comp,name,load=struct.unpack('<7I',rd(f0+28*i,28))
        print('F',cstr(name),real,comp,hex(load),hex(attr))
