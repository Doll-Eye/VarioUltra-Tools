# usage: extract_cf_roms.py <img.bin from tools/nkbin.py> <toc.txt> <outdir>
# Writes the GAC_*.dll files from the ROM as plain assembly names (mscorlib.dll, System.dll ...).
import sys,re,os
img=open(sys.argv[1],'rb').read(); START=0x80200000
os.makedirs(sys.argv[3],exist_ok=True)
for l in open(sys.argv[2]):
    t=l.split()
    m=re.match(r'GAC_(.+?)_v3_5_0_0_cneutral_1\.dll$',t[1]) if t[0]=='F' else None
    if m:
        va=int(t[4],16); n=int(t[2])
        open(os.path.join(sys.argv[3],m.group(1)+'.dll'),'wb').write(img[va-START:va-START+n])
