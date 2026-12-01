import sys,glob,os
from PIL import Image,ImageChops
a,b=sys.argv[1:3]
for f in sorted(glob.glob(a+'/*.png')):
    x=Image.open(f).convert('RGB');y=Image.open(b+'/'+os.path.basename(f)).convert('RGB')
    d=ImageChops.difference(x,y);m=d.convert('L').point(lambda v:255 if v else 0)
    print(os.path.basename(f),x.size,'bbox',d.getbbox(),'n',m.histogram()[255])
