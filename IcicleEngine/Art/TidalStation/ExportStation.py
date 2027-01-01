"""Export the evaluated meshes and node transforms of TidalStation.blend.
blender -b TidalStation.blend -P ExportStation.py -- /path/to/project/Assets
Without a path this writes into a new Export directory beside the blend.
In a Station.scene that is there, only the entities with a mesh of the blend and their parents are replaced.
Identifiers are mesh object names.
"""
import json
from pathlib import Path
import struct
import sys
import bpy
import numpy as np

args = sys.argv[sys.argv.index('--')+1:] if '--' in sys.argv else []
out = Path(args[0]) if args else Path(bpy.path.abspath('//Export'))
(out/'Models').mkdir(parents=True,exist_ok=True)

# Treatment in the blend -> Material of the station. The engine's own surfaces take colors as light does, the
# station's square what was painted, which keeps dark colors apart in 8 bits.
LINEAR = True
finishes = {
    1: ('Concrete','tdmatcnc01',not LINEAR), 2: ('Floor','tdmatgnd01',not LINEAR), 3: ('Steel','tdmatste01',not LINEAR),
    4: ('Paint','tdmatpnt01',not LINEAR), 5: ('Rubber','tdmatrbr01',not LINEAR),
    9: ('Cliff','tdmatcff01',not LINEAR), 10: ('Boughs','tdmatbgh01',LINEAR), 11: ('Display','tdmatdsp01',not LINEAR),
    12: ('Beacon','tdmatbcn01',not LINEAR), 13: ('Spillway','tdmatspw01',not LINEAR), 14: ('Fabric','tdmatfab01',LINEAR),
    15: ('Bark','tdmatbrk01',LINEAR),
}
# The river is a Water of the Scene, and its mesh is left out.
RIVER = 8
# What a machine or a console takes along when it is moved.
FIXED_TO = {'Turbine': ('Rotor','Guard'), 'Console': ('ConsoleHood','ConsoleTray','ConsoleWristRest')}
# Each spillway has a square of foam, this far to each side of where it meets the river, a little above the calm water.
FOAM, SPREAD, LEVEL = 16, 10, -3.74
finishes[FOAM] = ('Foam','tdmatfam01',not LINEAR)
DISPLAY, BEACON, SPILLWAY = 11, 12, 13
# A lamp glows in the color it is painted, and each color is a Material.
LAMP = 6
lamps = {
    20: ('LampCold','tdmatgaw01',(188,243,255)), 21: ('LampWarm','tdmatgaw02',(255,189,119)), 22: ('LampRed','tdmatgaw03',(255,72,36)),
    23: ('LampGreen','tdmatgaw04',(74,243,173)), 24: ('LampTeal','tdmatgaw05',(110,214,207)),
}
finishes.update({key:(name,uid,LINEAR) for key,(name,uid,_) in lamps.items()})
# Leaves are painted as dark as their shaded side; the texture is up to this much lighter than the paint.
LEAF_GAIN = (.72+.84)**2
def convert(a):
    return np.ascontiguousarray(a[:,[0,2,1]]*[1.,1.,-1.],dtype='<f4')

def add(a,kind,bounds=False):
    data=np.ascontiguousarray(a)
    while len(payload)%4: payload.append(0)
    start=len(payload)
    payload.extend(data.tobytes())
    views.append(dict(buffer=0,byteOffset=start,byteLength=data.nbytes))
    acc=dict(bufferView=len(views)-1,type=kind,count=len(a),
             componentType={'f':5126,'I':5125,'H':5123,'B':5121}[data.dtype.char])
    if bounds:
        acc.update(min=a.min(0).tolist(),max=a.max(0).tolist())
    if data.dtype.char=='B': acc['normalized']=True
    accessors.append(acc)
    return len(accessors)-1

# Keep asset IDs stable when collections are reordered.
ids={'Valley':'tdstat1n01','Control':'tdstat1n02','Equipment':'tdstat1n03','Hydraulics':'tdstat1n04',
     'Approach':'tdstat1n05','PowerHouse':'tdstat1n06','Walkways':'tdstat1n07','Forest':'tdstat1n08'}
deps=bpy.context.evaluated_depsgraph_get()
scene=''
made=set(ids)
for group,uid in ids.items():
    payload=bytearray()
    views,accessors,meshes,nodes,painted=[],[],[],[],[]
    scene+=f'''
[[entities]]
id = "{group}"

[entities.components."icicle.Transform"]
'''
    objects=sorted(bpy.context.scene.objects,key=lambda obj:obj.name)
    for obj in objects:
        if obj.type!='MESH': continue
        category='Forest' if obj.name.startswith('Woodland') else obj.users_collection[0].name
        if category!=group: continue
        current=obj.evaluated_get(deps)
        mesh=current.to_mesh()
        mesh.calc_loop_triangles()
        count=len(mesh.vertices)
        xyz=np.empty((count,3),'f')
        mesh.vertices.foreach_get('co',xyz.ravel())
        matrix=np.array(current.matrix_world.to_3x3())
        xyz=convert(xyz@matrix.T)
        indices=np.empty((len(mesh.loop_triangles),3),'i')
        mesh.loop_triangles.foreach_get('vertices',indices.ravel())
        n=np.empty((count,3),'f')
        if 'Shading' in mesh.attributes:
            mesh.attributes['Shading'].data.foreach_get('vector',n.ravel())
        else:
            mesh.vertices.foreach_get('normal',n.ravel())
        n=convert(n@np.linalg.inv(matrix))
        n/=np.maximum(np.linalg.norm(n,axis=1,keepdims=True),1e-7)
        n[np.sum(n*n,axis=1)<.01]=[0,1,0]
        rgba=np.empty((count,4),'f')
        if 'Paint' in mesh.color_attributes:
            mesh.color_attributes['Paint'].data.foreach_get('color_srgb',rgba.ravel())
        else: rgba[:]=.68
        rgba[:,3]=1
        kind=np.full(count,4,'i')
        if 'Treatment' in mesh.attributes:
            mesh.attributes['Treatment'].data.foreach_get('value',kind)
        uv=np.zeros((count,2),'f')
        if 'SprayUV' in mesh.attributes:
            spray=np.empty((count,3),'f')
            mesh.attributes['SprayUV'].data.foreach_get('vector',spray.ravel())
            mask=kind==10
            uv[mask]=spray[mask,:2]
        for vertex in np.unique(rgba[kind==LAMP],axis=0) if (kind==LAMP).any() else []:
            color=min(lamps,key=lambda key:np.abs(vertex[:3]*255-lamps[key][2]).sum())
            kind[(kind==LAMP)&(rgba==vertex).all(1)]=color
        # Leaves catch the light of the sky from above, whichever way their spray hangs.
        leafy=kind==10
        n[leafy]+=[0,.5,0]
        n[leafy]/=np.maximum(np.linalg.norm(n[leafy],axis=1,keepdims=True),1e-7)
        prims=[]
        corner=kind[indices[:,0]]
        place=convert(np.array([current.matrix_world.translation]))[0]
        # Which of its kind it is, for the surfaces that differ from one to the next: Console03 is number 2.
        number=int(obj.name[-2:])-1 if np.isin(corner,(DISPLAY,BEACON,SPILLWAY)).any() else None
        # These lie on the object itself, so that it looks the same wherever it stands: a screen from corner to corner, a spillway in
        # meters across and down the chute, its foam in meters from where the two meet.
        mask=kind==DISPLAY
        if mask.any():
            low,high=xyz[mask].min(0),xyz[mask].max(0)
            uv[mask]=np.stack([(xyz[mask,0]-low[0])/(high[0]-low[0]),(high[1]-xyz[mask,1])/(high[1]-low[1])],1)
        mask=kind==SPILLWAY
        if mask.any():
            uv[mask]=np.stack([xyz[mask,0],xyz[mask,2]+place[2]+59],1)
            foot=np.array([0,LEVEL-place[1],-45.3+.52*np.cos(number*18)-place[2]])
            square=np.array([[-1,-1],[-1,1],[1,1],[1,-1]])*SPREAD
            first=len(xyz)
            xyz=np.concatenate([xyz,(foot+np.stack([square[:,0],square[:,0]*0,square[:,1]],1)).astype('f')])
            n=np.concatenate([n,np.tile([[0,1,0]],(4,1)).astype('f')])
            rgba=np.concatenate([rgba,np.ones((4,4),'f')])
            uv=np.concatenate([uv,square.astype('f')])
            indices=np.concatenate([indices,np.array([[0,1,2],[0,2,3]],'i')+first])
            corner=np.concatenate([corner,[FOAM,FOAM]])
        for finish in np.unique(corner):
            if finish==RIVER: continue
            used,part=np.unique(indices[corner==finish],return_inverse=True)
            paint=np.clip(rgba[used],0,1)
            if finishes[finish][2]: paint[:,:3]**=2
            if finish==10: paint[:,:3]=np.minimum(paint[:,:3]*LEAF_GAIN,1)
            attrib=dict(POSITION=add(xyz[used],'VEC3',True),NORMAL=add(n[used],'VEC3'),
                        COLOR_0=add(np.rint(paint*255).astype('B'),'VEC4'),TEXCOORD_0=add(uv[used],'VEC2'))
            if finish not in painted: painted.append(finish)
            prims.append(dict(attributes=attrib,material=painted.index(finish),
                              indices=add(part.astype('H' if len(used)<65536 else 'I').ravel(),'SCALAR')))
        if not prims:
            current.to_mesh_clear()
            continue
        made.add(obj.name)
        meshes.append(dict(name=obj.name,primitives=prims))
        pos=[round(float(i),6) for i in place]
        nodes.append(dict(name=obj.name,mesh=len(meshes)-1,translation=pos))
        parent=next((f'{on}0{obj.name[-1]}' for on,parts in FIXED_TO.items() if obj.name.rstrip('0123456789') in parts),group)
        if parent!=group:
            pos=[round(float(i),6) for i in place-convert(np.array([bpy.data.objects[parent].matrix_world.translation]))[0]]
        scene+=f'''
[[entities]]
id = "{obj.name}"

[entities.components."icicle.ChildOf"]
parent = "{parent}"

[entities.components."icicle.MeshRenderer"]
mesh = "icicle.mesh:{uid}#mesh/{obj.name}"
{f'number = {number}{chr(10)}' if number else ''}
[entities.components."icicle.Transform"]
translation = {pos}
'''
        if 'unit' in obj:
            scene+=f'''
[entities.components."tide.Rotor"]
unit = {obj['unit']}
axis = {list(obj['axis'])}
'''
        current.to_mesh_clear()
    if not nodes: raise RuntimeError(group)
    while len(payload)%4: payload.append(0)
    doc=dict(asset={'version':'2.0','generator':bpy.app.version_string+' / Blender Tidal Station'},
             scene=0,scenes=[dict(nodes=list(range(len(nodes))))],nodes=nodes,
             materials=[dict(name=finishes[f][0]) for f in painted],
             meshes=meshes,buffers=[dict(byteLength=len(payload))],bufferViews=views,accessors=accessors)
    header=json.dumps(doc,separators=(',',':'),allow_nan=False).encode()
    header+=b' '*((-len(header))%4)
    path=out/'Models'/(group+'.glb')
    with path.open('wb') as file:
        file.write(struct.pack('<4sIII4s',b'glTF',2,28+len(payload)+len(header),len(header),b'JSON'))
        file.write(header)
        file.write(struct.pack('<I4s',len(payload),b'BIN\0'))
        file.write(payload)
    named=''.join(f'{finishes[f][0]} = "icicle.material:{finishes[f][1]}"\n' for f in painted)
    # Leaves let light through; as a solid body the forest would keep it out of the valley.
    fields='sdfResolution = 0\n' if group=='Forest' else ''
    path.with_suffix('.glb.import').write_text(f'id = "{uid}"\n{fields}\n[materials]\n{named}')
    print(group,len(nodes),len(payload))
path=out/'Station.scene'
if path.exists():
    first,*blocks=path.read_text(encoding='utf8').rstrip().split('\n\n[[entities]]\n')
    kept=[b for b in blocks if b.split('"',2)[1] not in made and 'mesh = "icicle.mesh:tdstat1n0' not in b]
    scene='\n\n[[entities]]\n'.join([first,*kept])+'\n'+scene
path.write_text(scene,encoding='utf8')
