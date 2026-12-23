# cmp.py BASE_TAG NEW_TAG : after run.sh on several files, list programs whose result differs between two tags
import glob,os,re,sys
from collections import Counter
here=os.path.dirname(os.path.abspath(__file__)); a,b=sys.argv[1:3]; tot=Counter()
def load(p):
    r={}; n=None
    for l in open(p,errors='replace'):
        m=re.match(r'=== (\S+)',l)
        if m: n=m[1]; continue
        for k in ('OK','LOUD','SILENT','BADINPUT'):
            if n and l.startswith(k): r[n]=k
    return r
for d in sorted(glob.glob(here+'/p/*')):
    if not(os.path.exists(f'{d}/{a}.out') and os.path.exists(f'{d}/{b}.out')): continue
    x,y=load(f'{d}/{a}.out'),load(f'{d}/{b}.out')
    for n in sorted(set(x)|set(y)):
        u,v=x.get(n,'NONE'),y.get(n,'NONE'); tot[u,v]+=1
        if u!=v: print('WORSE ' if (u=='OK' or v=='SILENT' or v=='NONE') else 'better',os.path.basename(d),n,u,'->',v)
print(tot)
