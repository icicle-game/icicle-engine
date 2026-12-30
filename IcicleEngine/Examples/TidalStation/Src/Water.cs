internal static partial class StationShader
{
    private const string Water = """
// Overscan keeps displaced reflections in view at the screen edges.
const mirrorScale = .77;
// Deep water dispersion, returning the height and its two horizontal derivatives.
fn swell(p: vec2f, k: vec2f, amplitude: f32) -> vec3f {
    let phase = dot(p,k)-sqrt(9.81*length(k))*frame.data.x;
    return amplitude*vec3f(sin(phase),cos(phase)*k);
}
fn surge(p: vec2f) -> vec3f {
    return swell(p,vec2f(.73,.42),.047) + swell(p,vec2f(1.17,-.93),.026)
        + swell(p,vec2f(.85,2.53),.014) + swell(p,vec2f(-2.18,1.35),.013)
        + swell(p,vec2f(3.47,1.85),.009) + swell(p,vec2f(-1.84,4.27),.006);
}
fn flow(p: vec3f) -> vec2f {
    let t = frame.data.x;
    let stream = vec2f(p.x,p.z-11.3*t);
    return grain(stream*vec2f(.36,.047),.7).rg-.5
        + .41*(grain(stream*vec2f(.91,.16),1.3).rg-.5);
}
fn displace(p: vec3f, m: u32) -> vec3f {
    if m==8u { return p+vec3f(0,surge(p.xz).x,0); }
    if m==13u {
        let noise = flow(p);
        return p+vec3f(noise.y*.16,noise.x*.68,noise.x*.31)*smoothstep(-59.,-46.,p.z);
    }
    return p;
}
fn waterfall(p: vec3f, n: vec3f, dir: vec3f, dist: f32) -> vec3f {
    let t = frame.data.x;
    let stream = vec2f(p.x,p.z-11.3*t);
    let f = flow(p);
    let spray = grain(stream*vec2f(1.68,.43)+.04*f,log2(max(.1,dist*864./frame.lens.w))).r;
    let fall = smoothstep(-58.,-45.,p.z);
    let core = grain(stream*vec2f(.042,.015)+f*.017,1.).r;
    let bubbles = fall*.81 + (spray-.5)*.64 + f.x*.63 + f.y*.36 + core*.48-.19;
    let glint = pow(clamp(dot(reflect(dir, normalize(n+vec3f(f,.08))),sun),0.,1.),48.);
    let waterColor = vec3f(.028,.108,.102) + vec3f(.24,.36,.38)*pow(1.-max(0.,dot(n,-dir)),3.);
    let body = mix(waterColor,vec3f(.96,1.17,1.24)*(.36+.88*spray),smoothstep(-.07,.84,bubbles));
    return body*(.51+.61*visibility(p,n)) + glint*vec3f(1.9,1.37,.83);
}
fn water(p: vec3f, dir: vec3f, dist: f32, bottom: f32) -> vec3f {
    let t = frame.data.x;
    let uv = p.xz;
    let lod = log2(max(1.,dist*59./frame.lens.w));
    let lane = clamp(round((uv.x+80.)*.1),0.,5.);
    let impact = uv-vec2f(-80.+10.*lane,-45.3+.52*cos(lane*18.));
    let radius = length(impact);
    let wake = 1.-smoothstep(1.,10.,radius);
    let small = swell(uv,vec2f(4.15,6.8),.0045) + swell(uv,vec2f(-1.2,10.3),.0026);
    let gust = grain(uv*.009-vec2f(.009,.002)*t,lod).r;
    let capillary = grain(uv*.155-vec2f(.084,.016)*t,lod+1.3);
    let wind = (grain(uv*vec2f(.051,.033)-vec2f(.034,.009)*t,lod).gb-.5)*.107 +
        (capillary.bg-.5)*.072 + (grain(uv*.34+vec2f(.026,-.091)*t,lod+2.5).gb-.5)*.037;
    let ripple = impact/max(.01,radius) * cos(radius*3.4-t*5.76) * wake*.119;
    let slope = surge(uv).yz + small.yz + ripple + wind*(.49+.96*gust+2.*wake);
    let n = normalize(vec3f(-slope.x,1.,-slope.y));
    let r = reflect(dir,n);
    let shade = visibility(p,n);
    let ndv = clamp(dot(n,-dir),0.,1.);
    let fresnel = .021 + .979*pow(1.-ndv,5.);
    let transmission = exp(-vec3f(.8,.42,.31)*bottom / sqrt(.438+.562*ndv*ndv));
    let floorColor = vec3f(.148,.185,.114)*(.29+.87*grain(uv*.095+slope*.041,lod).r);
    let body = mix(vec3f(.006,.045,.054),floorColor,transmission);
    let light = body*(.44+shade*(.59+.72*gust)) + vec3f(.004,.017,.014)*smoothstep(-3.85,-3.71,p.y);
    // Project the reflected ray into the mirrored camera. A nearby pier moves
    // much less across a wave than the distant horizon does.
    let clip = project(p);
    let q = clip.xy/clip.w*mirrorScale*vec2f(.5,-.5)+.5;
    let mirrorRay = vec3f(r.x,-abs(r.y),r.z);
    let proj = project(frame.camera[3].xyz+mirrorRay);
    let horizon = proj.xy*mirrorScale/max(.1,proj.w)*vec2f(.5,-.5)+.5;
    let depth = textureSampleLevel(reflected,loops,bound(q),0.).a;
    let parallax = select(.85,clamp(1.-clip.w/max(.1,depth),.04,.79),depth>.1);
    let lookup = mix(q,horizon,parallax);
    let object = textureSampleLevel(reflected,loops,bound(lookup),0.);
    let valid = smoothstep(.0,.4,object.a-clip.w) * (1.-smoothstep(.466,.499,max(abs(lookup.x-.5),abs(lookup.y-.5))));
    let reflection = mix(sky(mirrorRay*vec3f(1,-1,1))*.74,object.rgb,valid);
    let drift = uv - vec2f(.12,.38)*t + wind;
    let f = grain(drift*.137,lod+.52).r + .47*grain(drift*.7,lod+2.8).r;
    let shore = (1.-smoothstep(.23,1.27,bottom+(.15*sin(4.*t+bottom*9.)+.085*(gust-.5))))*.65;
    let foam = smoothstep(1.21,1.56, f+1.01*wake+shore);
    let spec = pow(max(0.,dot(r,sun)),1024.);
    let color = mix(light,reflection,fresnel)+vec3f(2.7,1.96,1.22)*spec*shade;
    return mix(color,vec3f(.91,1.04,1.1)*(.42+.49*shade),foam);
}
""";
}
