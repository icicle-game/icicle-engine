internal static partial class StationShader
{
    private const string Film = """
@group(0) @binding(10) var hdr: texture_2d<f32>;
@group(0) @binding(11) var glowMap: texture_2d<f32>;
@group(0) @binding(13) var previousHdr: texture_2d<f32>;

@fragment fn resolve(@builtin(position) pixel: vec4f) -> @location(0) vec4f {
    let xy = vec2i(pixel.xy);
    let uv = pixel.xy/frame.lens.zw;
    // Only the raster inputs are jittered. History and the displayed image share fixed pixel centers.
    let now = fetch(uv + jitterUv());
    let z = textureLoad(depthMap,xy,0);
    let distanceZ = .06/max(z,.00004);
    let fresh = vec4f(now,distanceZ);
    if frame.probeOrigin.w < .5 { return fresh; }
    let travel = select(vec3f(0),frame.camera[3].xyz-frame.previous[3].xyz,z>0.);
    let p = travel + cameraRay(uv)*distanceZ;
    let d = -dot(p,frame.previous[2].xyz);
    let proj = vec2f(dot(p,frame.previous[0].xyz),dot(p,frame.previous[1].xyz));
    if d < .06 { return fresh; }
    let q = .5+vec2f(.5,-.5)*frame.lens.xy*proj/d;
    if any(abs(q-.5) > .5-.5/frame.lens.zw) { return fresh; }
    let old = textureSampleLevel(previousHdr,loops,q,0.);
    let nearest = textureLoad(previousHdr,vec2i(q*frame.lens.zw),0).w;
    // Subpixel coverage can alternate between a cable and the sky even with a fixed camera.
    let motion = length((q-uv)*frame.lens.zw);
    if motion > .5 && abs(nearest-d) > max(.037,.026*d) { return fresh; }
    // Limit reprojected radiance to the local envelope to reject newly uncovered surfaces.
    var low = now;
    var high = now;
    for (var i = 0; i < 4; i++) {
        let step = array<vec2i,4>(vec2i(-1,0),vec2i(0,-1),vec2i(1,0),vec2i(0,1));
        let tap = textureLoad(hdr,clamp(xy+step[i],vec2i(0),vec2i(frame.lens.zw)-1),0).rgb;
        low = min(low,tap);
        high = max(high,tap);
    }
    let m = u32(round(textureLoad(paintMap,xy,0).w*255.));
    let dynamic = m==8u || m==13u || m==11u;
    let moving = smoothstep(.05,.5,motion);
    let weight = select(mix(.91,.83,moving),.26,dynamic) * (1.-.76*moving*smoothstep(.022,.19,abs(old.w-d)/d));
    let margin = .003+.09*now;
    return vec4f(mix(now,clamp(old.rgb,low-margin,high+margin),weight),distanceZ);
}

fn bound(uv: vec2f) -> vec2f {
    let border = .5/frame.lens.zw;
    return clamp(uv, border, 1.-border);
}
fn fetch(uv: vec2f) -> vec3f {
    return textureSampleLevel(hdr,loops,bound(uv),0.).rgb;
}
@fragment fn bloom(@builtin(position) pixel: vec4f) -> @location(0) vec4f {
    let uv = pixel.xy*4. / frame.lens.zw;
    var total = vec3f(0);
    var weight = 0.;
    for (var j = -3; j <= 3; j++) {
        for (var i = -3; i <= 3; i++) {
            let d = vec2f(f32(i), f32(j));
            let w = exp(-dot(d,d)*.184);
            let color = fetch(uv + d * 2.76 / frame.lens.zw);
            total += w * max(vec3f(0),color-.61);
            weight += w;
        }
    }
    return vec4f(total/weight,1);
}
fn reflectedLight(p: vec3f, r: vec3f, jitter: f32) -> vec3f {
    var prev = .025;
    for (var i = 0; i < 22; i++) {
        let travel = prev*1.23 + .034 + .01*jitter;
        let proj = project(p + travel*r);
        let q = (proj.xy/proj.w)*vec2f(.5,-.5)+.5;
        if proj.w<.03 || any(abs(q-.5)>vec2f(.499)) { break; }
        let z = textureLoad(depthMap,vec2i(q*frame.lens.zw),0);
        let d = proj.w-.06/max(z,.00001);
        if d>0. && d < .55+travel*.23 {
            var a = prev;
            var b = travel;
            var hit = q;
            var error = d;
            for (var k=0; k<4; k++) {
                let t = (a+b)*.5;
                let mid = project(p+t*r);
                hit = mid.xy / mid.w * vec2f(.5,-.5)+.5;
                let g = textureLoad(depthMap,vec2i(hit*frame.lens.zw),0);
                error = mid.w-.06/max(g,.00001);
                if error>0. { b=t; } else { a=t; }
            }
            if abs(error) < .46 {
                let fade = 1.-smoothstep(.34,.5,max(abs(hit.x-.5),abs(hit.y-.5)));
                return min(vec3f(6), fetch(hit-jitterUv()))*fade;
            }
        }
        prev = travel;
    }
    return vec3f(0);
}
fn haze(uv: vec2f) -> vec3f {
    var color = textureSampleLevel(glowMap, loops, bound(uv), 0.).rgb;
    var ring = vec2f(.0,1.);
    for (var i=0; i<16; i++) {
        ring = vec2f(ring.x*-.737-ring.y*.675,ring.x*.675-ring.y*.737);
        let delta = ring * (5.3+2.95*f32(i))/frame.lens.zw;
        color += .046*textureSampleLevel(glowMap,loops,bound(uv+delta),0.).rgb;
    }
    return color;
}
fn tone(x: vec3f) -> vec3f {
    let a = max(vec3f(0.),x);
    return clamp((a*(2.51*a+.03))/(a*(2.43*a+.59)+.14), vec3f(0), vec3f(1));
}
fn smoothEdges(uv: vec2f) -> vec3f {
    let dx = vec2f(1,0)/frame.lens.zw;
    let dy = vec2f(0,1)/frame.lens.zw;
    let weights = vec3f(.28,.6,.12);
    let c = fetch(uv);
    let a = dot(fetch(uv-dx-dy),weights);
    let b = dot(fetch(uv+dx-dy),weights);
    let d = dot(fetch(uv-dx+dy),weights);
    let e = dot(fetch(uv+dx+dy),weights);
    let grad = vec2f(d+e-a-b,a+d-b-e);
    let scale = max(abs(grad.x),abs(grad.y));
    if scale<.034 { return c; }
    let offset = .72*grad/(scale+.11)/frame.lens.zw;
    return c*.42+.29*(fetch(uv+offset)+fetch(uv-offset));
}
@fragment fn develop(@builtin(position) pixel: vec4f) -> @location(0) vec4f {
    let xy = vec2i(pixel.xy);
    let uv = pixel.xy / frame.lens.zw;
    let z = textureLoad(depthMap,xy,0);
    let mat = u32(round(textureLoad(paintMap,xy,0).a*255.));
    let n = textureLoad(normalMap,xy,0);
    var color = fetch(uv);
    if frame.aa > 0. { color = smoothEdges(uv); }
    let noise = rand(pixel.xy);
    if (u32(frame.effects) & 4u) != 0u && z > .0016 && n.w>.08 && (mat == 1u || mat == 2u || mat == 3u) {
        let dir = viewRay(uv);
        let p = frame.camera[3].xyz + dir*(.06/z);
        let v = normalize(dir);
        let r = reflect(v,normalize(n.xyz));
        let spec = .06 + .7*pow(1.-clamp(dot(-v,n.xyz),0.,1.),4.);
        color += reflectedLight(p+n.xyz*.025,r,noise)*spec*n.w;
    }
    let indoor = room(frame.camera[3].xyz);
    if (u32(frame.effects) & 32u) != 0u { color += haze(uv) * mix(.064,.15,indoor); }
    let radius = uv - .5;
    let corrected = color * mix(.71,1.05,indoor) * (1.-.73*dot(radius,radius));
    let film = tone(corrected);
    let gray = dot(film,vec3f(.28,.62,.1));
    let grade = mix(vec3f(gray),film,.9) * vec3f(1.026,.998,.982) + vec3f(.004,.009,.014);
    var ldr = clamp(grade+vec3f(noise-.5)*.008,vec3f(.0),vec3f(1.));
    let fps = frame.speeds[1].z;
    let pt = pixel.xy / clamp(frame.lens.w / 950.,1.,1.7) - 12.;
    if fps >= 0. && all(pt >= vec2f(0)) && all(pt < vec2f(110,31)) {
        ldr = mix(ldr,vec3f(.005,.012,.019),.86);
        if pt.x<2. { ldr = vec3f(.04,.9,.68); }
        if pt.y>5. && pt.y<26. {
            let y = 1905.+(pt.y-15.5)*3.6;
            if pt.x>65. && pt.x<104. {
                ldr += displayTexel(vec2f(1500.+(pt.x-65.)*3.6,y),1.6);
            } else if pt.x>7. && pt.x<59. {
                let pos = (pt.x-7.)/13.;
                let place = vec4f(1000.,100.,10.,1.)[u32(pos)];
                if fps>=place || place==1. {
                    let digit = floor(fps/place)%10.;
                    ldr += displayTexel(vec2f((digit+fract(pos))*48.,y),1.6);
                }
            }
        }
    }
    return vec4f(select(pow(ldr,vec3f(1./2.2)),ldr,frame.data.y>.5),1);
}
""";
}
