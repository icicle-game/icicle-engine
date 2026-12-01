import json,glob,os,hashlib
for d in sorted(glob.glob('runs/*-new')):
    n=os.path.basename(d)[:-4]; b=d[:-4]+'-base'
    if not(os.path.exists(b+'/report.json') and os.path.exists(d+'/report.json')): print(n,'missing'); continue
    a,c=json.load(open(d+'/report.json')),json.load(open(b+'/report.json'))
    print(n,'ok',a.get('ok'),c.get('ok'),'hash eq',a.get('worldHash',a.get('hash'))==c.get('worldHash',c.get('hash')), 'hashes eq',a.get('hashes')==c.get('hashes'), len(a.get('hashes') or []), 'scene eq', open(d+'/end.scene').read()==open(b+'/end.scene').read() if os.path.exists(d+'/end.scene') and os.path.exists(b+'/end.scene') else None)
    if not a.get('ok'): print('  ',str(a.get('error'))[:200], str(c.get('error'))[:200])
    for f in sorted(glob.glob(d+'/*.png')):
        g=b+'/'+os.path.basename(f)
        if os.path.exists(g): print('   ',os.path.basename(f), 'identical' if open(f,'rb').read()==open(g,'rb').read() else 'DIFFERS')
