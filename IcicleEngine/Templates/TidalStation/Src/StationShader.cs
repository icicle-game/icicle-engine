internal static partial class StationShader
{
    internal const string Source = """
struct Frame {
    camera: mat4x4f,
    lens: vec4f,
    data: vec4f,
    probeOrigin: vec4f,
    probeStep: vec4f,
    previous: mat4x4f,
    jitter: vec2f,
    aa: f32,
    effects: f32,
    speeds: array<vec4f,2>,
    history: array<vec4f,186>,
}
@group(0) @binding(0) var<uniform> frame: Frame;
@group(0) @binding(1) var depthMap: texture_depth_2d;
@group(0) @binding(2) var paintMap: texture_2d<f32>;
@group(0) @binding(3) var normalMap: texture_2d<f32>;
@group(0) @binding(4) var shadowMap: texture_depth_2d;
@group(0) @binding(5) var weatherMap: texture_2d<f32>;
@group(0) @binding(6) var loops: sampler;
@group(0) @binding(7) var pcf: sampler_comparison;
@group(0) @binding(8) var valleyShadow: texture_depth_2d;
@group(0) @binding(9) var reflected: texture_2d<f32>;

@group(0) @binding(12) var irradiance: texture_3d<f32>;

@group(0) @binding(14) var clearance: texture_depth_2d;
@vertex fn underneath(@location(0) p: vec3f) -> @builtin(position) vec4f {
    return vec4f(p.x*.1, -(p.z+76.)*.1, 1.-(p.y-.0005)*.5,1);
}
fn floorShadow(p: vec3f) -> f32 {
    let uv = (p.xz+vec2f(10,86))*.05;
    let size = vec2f(textureDimensions(clearance));
    var v = vec2f(1,0);
    var total = 0.;
    for (var i=0; i<32; i++) {
        let f = f32(i)/32.;
        let radius = .035*f+.64*f*f;
        let d = textureLoad(clearance,vec2i((uv+radius*v*.05)*size),0);
        let height = (1.-d)*2.;
        total += (1.-smoothstep(.25,1.54,height)) * smoothstep(.36*radius,1.85*radius+.0001,height);
        v = vec2f(v.x * -.73737 - v.y * .67549, v.x * .67549 + v.y * -.73737);
    }
    return 1.-.94*total/32.;
}
fn bouncedLight(p: vec3f, n: vec3f) -> vec3f {
    let dim = vec3f(textureDimensions(irradiance));
    let cell = clamp((p + n*.32 - frame.probeOrigin.xyz) / frame.probeStep.xyz, vec3f(0), dim-1.);
    return textureSampleLevel(irradiance, loops, (cell+.5)/dim, 0.).rgb * frame.data.w;
}

const sun = vec3f(-.822, .429, .371);
const sunRight = vec3f(.411, 0, .912);
fn sunClip(p: vec3f) -> vec4f {
    let r = p - vec3f(0,4,-19);
    let u = cross(sun, sunRight);
    return vec4f(dot(r,sunRight)/78, dot(r,u)/47, .5 + dot(r,sun)/245, 1);
}
struct Surface {
    @builtin(position) clip: vec4f,
    @location(0) normal: vec3f,
    @location(1) color: vec3f,
    @location(3) world: vec3f,
    @location(2) @interpolate(flat) material: u32,
    @location(4) twig: vec2f,
}
fn valleyClip(p: vec3f) -> vec4f {
    let q = p - vec3f(0,54,-18);
    return vec4f(dot(q,sunRight)/358., dot(q,cross(sun,sunRight))/212., .5+dot(q,sun)/976.,1);
}
fn sunlight(p: vec3f) -> f32 {
    let clip = valleyClip(p);
    if any(abs(clip.xy) > vec2f(.998)) { return 1.; }
    return textureSampleCompareLevel(valleyShadow,pcf,clip.xy*vec2f(.5,-.5)+.5,clip.z+.00021);
}
@group(0) @binding(16) var foliageMap: texture_2d<f32>;
@group(0) @binding(17) var cliffMap: texture_2d<f32>;
fn twigUv(m: u32) -> vec2f {
    return vec2f(f32((m>>8u)&4095u),f32(m>>20u))/4095.;
}
// The same individual sprays cut silhouettes in camera, reflected and sun views.
fn leaves(i: Surface) -> f32 {
    let d = max(.0,log2(max(.01, i.clip.w*.12)));
    let sample = textureSampleLevel(foliageMap,loops,i.twig,clamp(d+.58,1.12,4.6)).r;
    if sample < .233 { discard; }
    return sample;
}
@vertex fn sunVertex(@location(0) p: vec3f, @location(1) n: vec3f,
                     @location(3) m: u32) -> Surface {
    return Surface(sunClip(p),n,vec3f(0),p,m&255u,twigUv(m));
}
@vertex fn valleyVertex(@location(0) p: vec3f, @location(1) n: vec3f,
                        @location(3) m: u32) -> Surface {
    return Surface(valleyClip(p),n,vec3f(0),p,m&255u,twigUv(m));
}
@fragment fn cutout(i: Surface) {
    if i.material == 8u { discard; }
    if i.material == 10u { _ = leaves(i); }
}
fn project(p: vec3f) -> vec4f {
    let r = p - frame.camera[3].xyz;
    let d = -dot(frame.camera[2].xyz, r);
    let screen = frame.lens.xy * vec2f(dot(r,frame.camera[0].xyz), dot(r,frame.camera[1].xyz));
    return vec4f(screen + d*frame.jitter/frame.lens.zw, .06, d);
}
fn pigment(rgb: u32) -> vec3f {
    return vec3f(f32(rgb>>16u), f32((rgb>>8u)&255u), f32(rgb&255u)) / 255;
}
@vertex fn mirror(@location(0) p: vec3f, @location(1) n: vec3f,
                  @location(2) rgb: u32, @location(3) m: u32) -> Surface {
    let clip = project(vec3f(p.x,-7.6-p.y,p.z));
    return Surface(vec4f(clip.xy*mirrorScale,clip.zw),n,pigment(rgb),p,m&255u,twigUv(m));
}
@fragment fn bank(i: Surface) -> @location(0) vec4f {
    if i.world.y <= -3.799 || i.material == 8u { discard; }
    var l = .34 + max(dot(i.normal,sun),0.) * 1.85;
    if i.material == 10u {
        let leaf = leaves(i);
        l = (.37+.92*max(0.,dot(i.normal,sun))*sunlight(i.world)) * (.43+leaf);
    } else if i.material == 9u { l = .31+(l-.34)*sunlight(i.world); }
    let fog = 1. - exp(-.00085 / i.clip.w);
    return vec4f(mix(i.color*i.color*l,vec3f(1.1,1.22,1.32),fog),1./i.clip.w);
}
@vertex fn sceneVertex(@location(0) p: vec3f, @location(1) n: vec3f,
                       @location(2) rgb: u32, @location(3) m: u32) -> Surface {
    let world = displace(p,m&255u);
    return Surface(project(world),n,pigment(rgb),world,m&255u,twigUv(m));
}
struct Properties {
    @location(0) color: vec4f,
    @location(1) normal: vec4f,
}
@fragment fn surface(i: Surface) -> Properties {
    if i.material == 10u {
        let leaf = leaves(i);
        let n = normalize(i.normal+vec3f(0.,leaf*.56,0.));
        return Properties(vec4f(i.color*(.72+.84*leaf),10./255.),vec4f(n,1));
    }
    var spec = select(0.,.37,i.material==3u);
    if (i.material==1u || i.material==2u) && i.normal.y>.7 && abs(i.world.y)<.1 {
        let p = frame.camera[3].xyz+viewRay(i.clip.xy/frame.lens.zw)/i.clip.w;
        let r = grain(p.xz*.064,.6);
        spec = smoothstep(.416,.72,.53*r.r+.47*grain(p.xz*.216,.7).r);
    }
    return Properties(vec4f(i.color, f32(i.material) / 255), vec4f(i.normal, spec));
}
@vertex fn fullscreen(@builtin(vertex_index) i: u32) -> @builtin(position) vec4f {
    return vec4f(f32((i << 1u) & 2u) * 2 - 1, f32(i & 2u) * 2 - 1, 0, 1);
}

fn jitterUv() -> vec2f {
    return frame.jitter * vec2f(.5,-.5) / frame.lens.zw;
}
fn cameraRay(uv: vec2f) -> vec3f {
    let r = (uv * vec2f(2,-2) - vec2f(1,-1)) / frame.lens.xy;
    return frame.camera[0].xyz * r.x + frame.camera[1].xyz * r.y - frame.camera[2].xyz;
}
fn viewRay(uv: vec2f) -> vec3f {
    return cameraRay(uv - jitterUv());
}
fn grain(q: vec2f, lod: f32) -> vec4f {
    return textureSampleLevel(weatherMap, loops, q, max(0., lod));
}
fn sunVisibility(c: vec3f) -> f32 {
    if any(abs(c.xy) > vec2f(.995)) { return 1; }
    return textureSampleCompareLevel(shadowMap, pcf, c.xy * vec2f(.5,-.5) + .5, c.z);
}
fn visibility(p: vec3f, n: vec3f) -> f32 {
    let c = sunClip(p + n * .041).xyz + vec3f(0,0,.00014);
    var value = 0.;
    let d = 1.36 / f32(textureDimensions(shadowMap).x);
    for (var y = -1; y <= 1; y++) {
        for (var x = -1; x <= 1; x++) {
            value += sunVisibility(c + vec3f(f32(x),f32(y),0)*d);
        }
    }
    return value * (1./9.);
}
fn atmosphere(r: vec3f) -> vec3f {
    let h = clamp(pow(max(.0001,r.y),.48),0.,1.);
    let sunDot = clamp(dot(sun,r),0.,1.);
    return mix(vec3f(1.48,1.39,1.22),vec3f(.06,.235,.48),h) +
        vec3f(1.9,1.25,.62) * pow(sunDot,13.);
}
fn sky(r: vec3f) -> vec3f {
    var base = atmosphere(r);
    let q = r.xz / max(r.y + .12, .07) * .128 + vec2f(.00068,.00032) * frame.data.x;
    let d = grain(q, 1.).r*.6 + grain(q*2.6,1.).r*.25 + grain(q*5.,2.).r*.15;
    let cloud = smoothstep(.42,.67,d) * smoothstep(.03,.35,r.y);
    let silver = max(0., grain(q - .009*sun.xz, 2.).r - d);
    let edge = vec3f(1.45,1.16,.84) * silver * 3.1;
    let fluffs = mix(vec3f(2.35,2.15,1.78), vec3f(.44,.55,.69), smoothstep(.5,.85,d)) + edge;
    base = mix(base,fluffs,cloud);
    let s = clamp(dot(sun,r),0.,1.);
    return base + vec3f(1.,.72,.37)*(3.4*pow(s,140.) + 24.*pow(s,4444.) + 65.*smoothstep(.99989,.99996,s));
}
fn rand(v: vec2f) -> f32 {
    return fract(52.982 * fract(dot(v, vec2f(.06711056,.00583715))));
}
fn occlusion(p: vec3f, n: vec3f, xy: vec2f, dist: f32) -> f32 {
    let sz = frame.lens.zw;
    let scale = min(112., .78 * sz.y / max(.05,dist));
    let angle = rand(xy+frame.probeStep.w*7.) * 6.283;
    var v = vec2f(cos(angle),sin(angle));
    var occ = 0.;
    for (var i = 0; i < 18; i++) {
        let f = (f32(i) + .5) / 18.;
        v = vec2f(v.x * -.73737 - v.y * .67549, v.x * .67549 - v.y * .73737);
        let uv = floor(xy + v * (1.7 + f*f*scale)) + .5;
        let depth = textureLoad(depthMap, vec2i(uv), 0);
        if depth > 0. {
            let delta = frame.camera[3].xyz + viewRay(uv / sz) * (.06/depth) - p;
            let d = length(delta);
            occ += max(0., dot(n,delta)/max(.001,d) - .079) * (1.-smoothstep(.02,1.25,d));
        }
    }
    return pow(max(.18, 1. - occ * .12),2.);
}
struct Material {
    base: vec3f,
    n: vec3f,
    roughness: f32,
    metal: f32,
    wet: f32,
}
fn cliff(p: vec3f, n: vec3f, lod: f32) -> vec3f {
    // Blend along the three principal planes to avoid streaks on vertical cliffs.
    let w = n*n*n*n;
    let x = textureSampleLevel(cliffMap,loops,p.zy,lod).rgb;
    let y = textureSampleLevel(cliffMap,loops,p.xz,lod).rgb;
    let z = textureSampleLevel(cliffMap,loops,p.xy,lod).rgb;
    return (w.x*x+w.y*y+w.z*z)/max(.001,w.x+w.y+w.z);
}
fn material(m: u32, rgb: vec3f, p: vec3f, n: vec3f, dist: f32) -> Material {
    var col = rgb * rgb;
    var rough = .63;
    var metal = 0.;
    var wet = 0.;
    var bump = .055;
    let v = abs(n);
    let side = v.x > v.z;
    let top = v.y > max(v.x,v.z);
    let uv = select(vec2f(select(p.x,p.z,side),p.y),p.xz,top);
    let tangent = select(vec3f(1,0,0),vec3f(0,0,1),side && !top);
    let bitangent = select(vec3f(0,1,0),vec3f(0,0,1),top);
    let lod = log2(max(.08, dist * 115. / frame.lens.w));
    let a = grain(uv*.126, lod);
    let b = grain(uv*.47, lod+1.9);
    let c = grain(uv*1.7, lod+3.8);
    let r = .51*a.r + .32*b.r + .17*c.r;
    let scratch = (grain(uv * vec2f(1.16,.065),lod+2.).r - .5);
    var slope = (b.gb - .5)*.57 + (c.gb - .5)*.43;
    if m == 1u || m == 2u {
        let span = select(vec2f(2.35,1.18),vec2f(2.7,3.36),top);
        let block = uv/span;
        let cell = (fract(block+.5)-.5) * span;
        let clearance = abs(cell);
        let edge = min(clearance.x, clearance.y);
        let aa = min(.075, dist/frame.lens.w*.48);
        let seam = (1. - smoothstep(.002,.009+aa,edge)) * .014 / (.014+aa);
        let seam2 = (1. - smoothstep(.0,.046+aa,edge));
        let pin = length(abs(cell)-vec2f(.18,.175));
        let pits = 1. - smoothstep(.016,.026+aa,pin);
        let seams = select(1.,.36,m==2u);
        let streaks = grain(uv * vec2f(.51,.016),lod+1.).r;
        col *= max(.18, .46 + r*.89 + scratch*.19 + (.2*rand(floor(block))) + .36*(a.a-.5));
        col *= 1. - (.69*seam+.16*seam2)*seams;
        col *= mix(vec3f(1),vec3f(.37,.27,.16),smoothstep(.68,.94,streaks*.57+a.r*.43));
        if !top {
            col *= 1. - .84*pits * .025/(.025+aa);
            col *= .77 + .23 * smoothstep(-.25,1.1,p.y-r*.7);
        }
        let granules = smoothstep(.2,.41,b.a) * smoothstep(.16,.34,c.r);
        col *= .76 + .24*granules;
        bump = select(.16,.07,top);
        slope += sign(cell) * (1.-smoothstep(vec2f(0),vec2f(.025+aa),clearance)) * .93*seams;
        rough = .71 - .22*r;
        if top && n.y > .8 && abs(p.y)<.11 && p.z > -68. {
            wet = smoothstep(.46,.65,r*.60+grain(p.xz*.055,lod).r*.40);
            col *= 1. - .47*wet;
            rough = mix(rough,.105,wet);
            bump *= 1.-.89*wet;
        }
    } else if m == 3u || m == 4u || m == 5u {
        let wear = grain(uv*vec2f(1.3,.17),lod+1.5).r;
        let rust = smoothstep(.71,.83,r*.40+wear*.3+a.r*.3);
        let grime = mix(vec3f(1),vec3f(.43,.38,.31),smoothstep(.56,.8,r + .13*scratch));
        col *= grime * (.77+r*.4 + (b.a-.5)*.22);
        col = mix(col,vec3f(.27,.089,.028)*(.26+1.7*c.r),rust);
        rough = .18+.36*a.r+rust*.21;
        metal = select(.13,.73,m==3u) * (1.-rust);
        if m == 5u { rough = .82; metal = .01; }
        bump = .046 + .2*rust;
    } else if m == 14u {
        let thread = cos(dot(uv, vec2f(1530,680))) * cos(dot(uv,vec2f(-710,1330)));
        let weave = thread * (1.-smoothstep(.001,.003,dist/frame.lens.w));
        col *= .78 + .39*c.a + .17*weave;
        rough = .84;
        bump = .13;
    } else if m == 9u {
        let uvw = vec3f(p.x+.23*p.z,p.y+.14*p.x-.26*p.z,p.z-.23*p.x);
        let wall = cliff(uvw*.011,n,lod-3.3);
        let face = cliff(p*.033+wall.gbr*.033,n,lod-1.44);
        let fine = cliff(uvw*.164,n,lod+.54);
        let distant = smoothstep(38.,149.,dist);
        let fracture = mix(.69*fine.r+.31*face.r,.43*wall.r+.38*face.r+.19*fine.r,distant);
        slope = 1.08*(wall.gb-.5)+1.36*(face.gb-.5)+1.13*(fine.gb-.5);
        let lightness = clamp(1.+(fracture-.5)*4.26,.22,1.89);
        let sunward = dot(n,sun);
        let exposed = smoothstep(.22,.75,n.y+.54*(wall.r-.5));
        let moss = exposed*(1.-smoothstep(35.,95.,p.y));
        let silt = smoothstep(-4.,2.,p.y+.65*face.r);
        let ice = smoothstep(109.,193.,p.y+.15*p.z+n.y*23.-sunward*14.+(wall.r-.5)*58.);
        let snow = ice*smoothstep(.36,.81,n.y+.57*(face.r-.49)-.28*sunward);
        col *= vec3f(.67,.68,.7)*(.5+.53*silt);
        col = mix(col,vec3f(.055,.079,.029)*(.64+.72*fine.r),moss*.94);
        col = mix(col,vec3f(.79,.86,.93),snow);
        col *= mix(lightness,.58+.42*lightness,snow);
        col *= 1.+(c.a-.5)*.14*(1.-distant);
        bump = .82-.45*snow;
        rough = .9;
    } else if m == 15u {
        col *= .86+b.r*.48;
        bump = .53;
        rough = .94;
    }
    let normal = normalize(n + bump * (tangent*slope.x + bitangent*slope.y));
    return Material(col, normal, rough, metal, wet);
}
fn room(p: vec3f) -> f32 {
    let x = abs(p.x);
    let hall = min(14.-x, min(-p.z,54.+p.z));
    let tunnel = min(3.-x, min(-52.-p.z,70.+p.z));
    let lab = min(10.-x, min(-68.-p.z,84.+p.z));
    return smoothstep(-.6,2.7,max(max(hall,tunnel),lab)) * (1.-smoothstep(12.,15.,p.y));
}
fn brdf(mat: Material, l: vec3f, v: vec3f) -> vec3f {
    let h = normalize(l+v);
    let nl = clamp(dot(mat.n,l),0.,1.);
    let nh = clamp(dot(mat.n,h),0.,1.);
    let nv = clamp(dot(mat.n,v),0.,1.);
    let a = max(.025,mat.roughness*mat.roughness);
    let d = a*a / max(.00001, pow(1.-nh*nh*(1.-a*a),2.));
    let f0 = mix(vec3f(.04), mat.base, mat.metal);
    let f = f0 + (1.-f0) * pow(1.-clamp(dot(h,v),0.,1.),5.);
    let k = (a+1.)*(a+1.)*.125;
    let g = max(.025, 4.*mix(nl,1.,k)*mix(nv,1.,k));
    return nl * (mat.base * (1.-mat.metal) + f * min(20., d/g));
}
fn pool(mat: Material, v: vec3f, r: vec3f, watts: vec3f) -> vec3f {
    return brdf(mat,normalize(r),v) * watts / (1. + dot(r,r));
}
fn shafts(p: vec3f, xy: vec2f) -> vec3f {
    if (u32(frame.effects) & 16u) == 0u { return vec3f(0); }
    let eye = frame.camera[3].xyz;
    let d = distance(eye,p);
    let r = normalize(p-eye);
    let length = min(d,70.);
    let stride = length / 24.;
    let start = rand(xy+frame.probeStep.w*7.);
    let phase = pow(max(0.,dot(r,sun)),4.);
    let base = vec3f(.017,.013,.008) * (1.+1.8*phase);
    var fog = vec3f(0.);
    let a = sunClip(eye).xyz;
    let b = sunClip(eye+r*length).xyz;
    for (var j = 0; j < 24; j++) {
        let f = (f32(j)+start) / 24.;
        let point = eye+r*length*f;
        if point.z<.8 && point.z > -53. && abs(point.x)<13.6 && point.y<13.4 {
            let light = sunVisibility(mix(a,b,f));
            let falloff = .24 + .76*clamp(1.-(point.x+11.)/20.,.0,1.);
            fog += (base*light*falloff + vec3f(.0004,.0008,.0011)) * stride;
        }
        if point.z< -34. && point.z > -55. && point.x< -24. && point.x > -85. && point.y<4. {
            let t = frame.data.x;
            let vapor = grain(vec2f(point.x+point.y*.5,point.z+point.y)*.067 - vec2f(.011,.032)*t,1.).r;
            let steam = (1.-smoothstep(-4.,-1.+vapor*6.,point.y)) * (1.-smoothstep(0.,8.,abs(point.z+45.)));
            fog += vec3f(.089,.105,.116) * vapor * steam * stride;
        }
    }
    return fog;
}

@group(0) @binding(15) var atlas: texture_2d<f32>;
fn displayTexel(pixel: vec2f, lod: f32) -> vec3f {
    return textureSampleLevel(atlas,loops,pixel/2048.,lod).rgb;
}
fn loadAt(unit: u32, sampleIndex: u32) -> f32 {
    return frame.history[unit*31u+sampleIndex/4u][sampleIndex%4u];
}
fn running(unit: u32) -> bool {
    return (u32(frame.data.z) & (1u << unit)) != 0u;
}
fn panel(p: vec3f, dist: f32) -> vec3f {
    let unit = u32(clamp(floor((p.x+6.)*.5),0.,5.));
    let at = clamp(vec2f((p.x+5.21-2.*f32(unit))/1.29+.5,.5-(p.y-1.72)/.782),
        vec2f(.002),vec2f(.998))*vec2f(1024,620);
    let lod = clamp(log2(730.*dist/frame.lens.w),0.,5.);
    let tile = vec2f(f32(unit%2u)*1024.,f32(unit/2u)*620.);
    var color = displayTexel(at+tile,lod);
    let speed = frame.speeds[unit/4u][unit%4u];
    let state = select(select(2.,1.,speed>0.),select(3.,0.,speed>=1.),running(unit));
    let accent = select(vec3f(1.,.27,.044),vec3f(.04,.79,.63),running(unit));
    let power = loadAt(unit,120u);
    if at.x>784. && at.x<1002. && at.y>5. && at.y<69. {
        color = displayTexel(at+vec2f(540.+state*230.-784.,1870.),lod);
    }
    if at.y>131. && at.y<218. {
        let column = clamp(floor((at.x-22.)/332.),0.,2.);
        let local = at.x-41.-column*332.;
        let fraction = vec3f(power,speed,power*.85+speed*.15)[u32(column)];
        let value = round(fraction*vec3f(144.,96.+5.4*f32(unit),305.)[u32(column)]);
        if local>0. && local<144. && at.y<210. {
            let index = floor(local/48.);
            let digit = floor(value/vec3f(100.,10.,1.)[u32(index)])%10.;
            color += displayTexel(vec2f(local%48.+digit*48.,at.y+1733.),lod);
        }
        if at.y>=210. && local>0. && local<fraction*275. { color = accent; }
    }
    let aa = clamp(exp2(lod)*.68,1.,7.);
    let chart = (at.x-79.)/564.;
    if chart>=0. && chart<=1. && at.y>298. && at.y<510. {
        let time = chart*120.;
        let j = min(119u,u32(time));
        let v = mix(loadAt(unit,j),loadAt(unit,j+1u),fract(time));
        let diff = at.y-(503.-200.*v);
        color += accent*(1.-smoothstep(1.,2.+aa,abs(diff)));
        if diff>0. && at.y<503. { color += accent*.12*exp(-diff*.017); }
    }
    let dir = vec2f(cos(2.548+4.328*power),sin(2.548+4.328*power));
    let r = at-vec2f(845,442);
    let d = length(r-dir*clamp(dot(dir,r),0.,91.));
    color += vec3f(1.,.47,.08)*(1.-smoothstep(2.,3.+aa,min(d,length(r)-6.)));
    return color*1.38+vec3f(.005,.009,.013);
}
@fragment fn lighting(@builtin(position) pixel: vec4f) -> @location(0) vec4f {
    let xy = vec2i(pixel.xy);
    let z = textureLoad(depthMap, xy, 0);
    let uv = pixel.xy / frame.lens.zw;
    let ray = viewRay(uv);
    let dir = normalize(ray);
    if z <= 0. { return vec4f(sky(dir)+shafts(frame.camera[3].xyz+dir*80.,pixel.xy),1); }
    let p = frame.camera[3].xyz + ray * (.06/z);
    let dist = distance(p,frame.camera[3].xyz);
    let raw = textureLoad(paintMap, xy, 0);
    let m = u32(round(raw.w*255.));
    let geom = textureLoad(normalMap, xy, 0);
    let n = normalize(geom.xyz);
    let fog = 1. - exp(-.00047 * dist - .00055*max(dist-86.,0.));
    let mist = shafts(p,pixel.xy);
    if m==8u { return vec4f(mix(water(p,dir,dist,geom.z),atmosphere(dir),fog)+mist,1); }
    if m==10u {
        let rim = pow(max(0.,dot(dir,sun)),3.);
        let sunlit = sunlight(p);
        let radiance = vec3f(.22,.29,.38)*(.75+.32*n.y) + sunlit*vec3f(1.53,1.31,.9)*
            (.18+.91*max(0.,dot(n,sun))+.34*rim+.23*max(0.,-dot(n,sun)));
        return vec4f(mix(raw.rgb*raw.rgb*radiance,atmosphere(dir),fog)+mist,1);
    }
    var mat = material(m,raw.rgb,p,n,dist);
    let inside = room(p);
    var ao = 1.;
    if (u32(frame.effects) & 2u) != 0u {
        ao = occlusion(p,n,pixel.xy,.06/z);
        if m==2u && abs(p.y)<.002 && p.z < -68. { ao *= floorShadow(p); }
    }
    let direct = select(visibility(p,n),sunlight(p+n*.15),m==9u);
    let v = -dir;
    var ambient = vec3f(.42,.55,.72);
    if inside > 0. {
        let indirect = bouncedLight(p,n);
        ambient = mix(ambient, vec3f(.026,.035,.048) + indirect*1.47, inside);
    }
    var env = ambient * (.66 + .32*mat.n.y) * mat.base * (1.-mat.metal*.68);
    let reflection = reflect(dir,mat.n);
    let fresnel = pow(1.-clamp(dot(mat.n,v),0.,1.),5.);
    env += ambient * (.1+.88*max(0.,reflection.y)) * (mat.base * mat.metal +
        (mat.wet * .75 + .21) * (.06+fresnel));
    var color = env*ao + vec3f(3.9,2.61,1.42)*direct*brdf(mat,sun,v)*(.55+.45*ao);
    if inside > .0 {
        var lights = vec3f(0);
        if p.z > -54. {
            let lampZ = floor((p.z+4.)/9.)*9.-4.;
            for (var i=0; i<2; i++) {
                let zPos = lampZ + f32(i)*9.;
                if zPos < 0. && zPos > -51. && zPos != -13. {
                    let dn = vec3f(0.,8.12,zPos)-p;
                    let beam = smoothstep(-.08,.9,normalize(dn).y);
                    lights += pool(mat,v,dn,vec3f(13.,16.,21.)*(.06+.94*beam));
                }
            }
            let row = clamp(round((-p.z-10.)/14.),0.,2.);
            for(var i=0u; i<=1u; i++) {
                let x = select(-2.81,2.81,i==1u);
                let lightPos = vec3f(x,3.14,-10.-14.*row);
                let lampColor = select(vec3f(1.8,.08,.02),vec3f(.064,1.26,1.07),running(u32(row)*2u+i));
                lights += pool(mat,v,lightPos-p,lampColor);
                let amber = vec3f(x,5.24,-10.-14.*row+1.);
                lights += pool(mat,v,amber-p,vec3f(3.94,1.4,.21));
            }
        } else if p.z > -68. {
            let lampZ = round((p.z+54.)/4.)*4.-54.;
            let lamp = vec3f(0.,3.73,lampZ);
            lights += pool(mat,v,lamp-p,vec3f(10.,6.1,2.8));
            let side = vec3f(2.08*sign(p.x),1.56,lampZ);
            lights += pool(mat,v,side-p,vec3f(.87,2.41,3.03));
        } else {
            let lampXZ = round(vec2f(p.x/3.,(p.z+70.)/5.)) * vec2f(3,5);
            let lamp = vec3f(lampXZ.x,5.31,lampXZ.y-70.);
            lights += pool(mat,v,lamp-p,vec3f(6.8,8.3,8.92));
            let screen = vec3f(2.*clamp(round((p.x+5.)/2.),0.,5.)-5.,1.66,-77.89);
            lights += pool(mat,v,screen-p,vec3f(.12,1.73,1.47));
            lights += pool(mat,v,vec3f(7.81*sign(p.x),3.82,p.z+.85)-p,vec3f(.42,1.45,2.11));
        }
        color += lights*inside*ao;
    }
    if m==13u { color = waterfall(p,n,dir,dist); }
    if m==14u { color += vec3f(.045,.059,.066) * fresnel * ao; }
    if m==6u { color = mat.base * 4.8; }
    if m==11u { color = panel(p,dist); }
    if m==12u {
        let id = 2u*u32(round((-p.z-10.)/14.)) + select(0u,1u,p.x>0.);
        color = select(vec3f(1.41,.076,.013),mat.base * (3.8 + .84*sin(4.*frame.data.x+f32(id))),running(id));
    }
    return vec4f(mix(color,atmosphere(dir),fog*(1.-.79*inside))+mist,1);
}
""" + Water + Film;
}
