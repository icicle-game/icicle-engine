"""Export the evaluated meshes and node transforms of TidalStation.blend.
blender -b TidalStation.blend -P ExportStation.py -- /path/to/project/Assets
Without a path this writes into a new Export directory beside the blend.
Back up engine edits before replacing Station.scene. Identifiers are mesh object names.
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
scene = '''id = "ts8s1t2v3w"
format = "icicle.scene@1"

[components]
"tide.Rotor" = 1
"tide.Displays" = 1
"tide.Footsteps" = 1
"icicle.Camera" = 1
"icicle.ChildOf" = 1
"icicle.MeshRenderer" = 1
"icicle.DirectionalLight" = 1
"icicle.Projection" = 1
"icicle.Transform" = 1

[[entities]]
id = "visitor"

[entities.components."tide.Footsteps"]
concrete = ["icicle.audio:tdsteps001", "icicle.audio:tdsteps002", "icicle.audio:tdsteps003", "icicle.audio:tdsteps004", "icicle.audio:tdsteps005", "icicle.audio:tdsteps006", "icicle.audio:tdsteps007", "icicle.audio:tdsteps008"]
steel = ["icicle.audio:tdsteps101", "icicle.audio:tdsteps102", "icicle.audio:tdsteps103", "icicle.audio:tdsteps104", "icicle.audio:tdsteps105", "icicle.audio:tdsteps106", "icicle.audio:tdsteps107", "icicle.audio:tdsteps108"]

[entities.components."tide.Displays"]
atlas = "icicle.texture:tdmntr7s01"
branches = "icicle.texture:tdneed1e01"
rock = "icicle.texture:tdsch1st01"

[entities.components."icicle.Camera"]
path = "tide.station"
clearColor = [0.44, 0.61, 0.79, 1.0]

[entities.components."icicle.Projection"]
kind = "perspective"
fovY = 1.05
near = 0.06
far = 1800.0

[entities.components."icicle.Transform"]
translation = [0.0, 1.68, 32.0]
rotation = [0.0549723, 0.0, 0.0, 0.9984879]

[[entities]]
id = "Afternoon"
[entities.components."icicle.DirectionalLight"]
color = [1.0, 0.92, 0.78]
intensity = 2.8
castShadows = 1

[entities.components."icicle.Transform"]
rotation = [-0.20, -0.53, -0.12, 0.815]
'''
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
for group,uid in ids.items():
    payload=bytearray()
    views,accessors,meshes,nodes=[],[],[],[]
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
        depth=np.zeros(count,'f')
        if 'Treatment' in mesh.attributes:
            mesh.attributes['Treatment'].data.foreach_get('value',kind)
            mesh.attributes['Depth'].data.foreach_get('value',depth)
        uv=np.column_stack((kind,depth)).astype('f')
        if 'SprayUV' in mesh.attributes:
            # Leaves store two UV coordinates alongside the material in UV0.
            spray=np.empty((count,3),'f')
            mesh.attributes['SprayUV'].data.foreach_get('vector',spray.ravel())
            mask=kind==10
            uv[mask,0]+=spray[mask,0]*.5
            uv[mask,1]=spray[mask,1]
        attrib=dict(POSITION=add(xyz,'VEC3',True),NORMAL=add(n,'VEC3'),
                    COLOR_0=add(np.rint(np.clip(rgba,0,1)*255).astype('B'),'VEC4'),TEXCOORD_0=add(uv,'VEC2'))
        prim=dict(attributes=attrib,indices=add(indices.astype('H' if count<65536 else 'I').ravel(),'SCALAR'),material=0)
        meshes.append(dict(name=obj.name,primitives=[prim]))
        pos=[round(float(i),6) for i in convert(np.array([current.matrix_world.translation]))[0]]
        nodes.append(dict(name=obj.name,mesh=len(meshes)-1,translation=pos))
        scene+=f'''
[[entities]]
id = "{obj.name}"

[entities.components."icicle.ChildOf"]
parent = "{group}"

[entities.components."icicle.MeshRenderer"]
mesh = "icicle.mesh:{uid}#mesh/{obj.name}"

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
             materials=[dict(name='Paint',doubleSided=True,pbrMetallicRoughness=dict(metallicFactor=0,roughnessFactor=.62))],
             meshes=meshes,buffers=[dict(byteLength=len(payload))],bufferViews=views,accessors=accessors)
    header=json.dumps(doc,separators=(',',':'),allow_nan=False).encode()
    header+=b' '*((-len(header))%4)
    path=out/'Models'/(group+'.glb')
    with path.open('wb') as file:
        file.write(struct.pack('<4sIII4s',b'glTF',2,28+len(payload)+len(header),len(header),b'JSON'))
        file.write(header)
        file.write(struct.pack('<I4s',len(payload),b'BIN\0'))
        file.write(payload)
    path.with_suffix('.glb.import').write_text(f'id = "{uid}"\nsdfResolution = 0\nstreaming = false\n')
    print(group,len(nodes),len(payload))
(out/'Station.scene').write_text(scene,encoding='utf8')
