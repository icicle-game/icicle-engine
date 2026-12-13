internal static partial class StationShader
{
    private const string Water = """
// Deep water dispersion, returning the height and its two horizontal derivatives.
fn swell(p: vec2f, k: vec2f, amplitude: f32) -> vec3f {
    let phase = dot(p,k)-sqrt(9.81*length(k))*frame.data.x;
    return amplitude*vec3f(sin(phase),cos(phase)*k);
}
fn surge(p: vec2f) -> vec3f {
    return swell(p,vec2f(.36,.77),.064) + swell(p,vec2f(-.55,1.47),.031)
        + swell(p,vec2f(.94,2.47),.016) + swell(p,vec2f(-2.18,1.35),.013);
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
    let bubbles = smoothstep(-58.,-46.,p.z) + (spray-.5)*.65 + f.x + f.y*.41;
    let waterColor = vec3f(.028,.108,.102) + vec3f(.24,.36,.38)*pow(1.-max(0.,dot(n,-dir)),3.);
    let body = mix(waterColor,vec3f(.96,1.17,1.24)*(.36+.88*spray),smoothstep(-.07,.84,bubbles));
    return body*(.56+.58*visibility(p,n));
}
fn water(p: vec3f, dir: vec3f, dist: f32, bottom: f32) -> vec3f {
    let t = frame.data.x;
    let uv = p.xz;
    let lod = log2(max(1.,dist*59./frame.lens.w));
    let lane = clamp(round((uv.x+80.)*.1),0.,5.);
    let impact = uv-vec2f(-80.+10.*lane,-45.3+.52*cos(lane*18.));
    let radius = length(impact);
    let wake = 1.-smoothstep(1.,10.,radius);
    let curl = vec2f(.77,.64);
    let small = swell(uv,vec2f(4.15,6.8),.006) + swell(uv,vec2f(-1.2,10.3),.003);
    let wind = (grain(uv*vec2f(.012,.044)-curl*.029*t,lod).gb-.5)*.124 +
        (grain(uv.yx*vec2f(.139,.058)-vec2f(.051,-.009)*t,lod+1.45).bg-.5)*.096 +
        (grain(uv*.384+vec2f(.026,-.091)*t,lod+3.).gb-.5)*.044;
    let ripple = impact/max(.01,radius) * cos(radius*3.4-t*5.76) * wake*.12;
    let slope = surge(uv).yz + small.yz + ripple + wind*(1.+2.*wake);
    let n = normalize(vec3f(-slope.x,1.,-slope.y));
    let r = reflect(dir,n);
    let shade = visibility(p,n);
    let ndv = clamp(dot(n,-dir),0.,1.);
    let fresnel = .021 + .979*pow(1.-ndv,5.);
    let sediment = grain(uv*.017,1.).r;
    let transmission = exp(-vec3f(.54,.245,.2)*bottom / max(.55,ndv));
    let waterBody = mix(vec3f(.009,.064,.071),vec3f(.157,.24,.159)*(.49+sediment),transmission);
    let light = waterBody*(.39 + shade*(.39+.72*sediment)) + vec3f(.008,.034,.027)*smoothstep(-3.85,-3.64,p.y);
    let clip = project(p);
    let q = clip.xy/clip.w*vec2f(.5,-.5)+.5;
    let distorted = q + vec2f(dot(n,frame.camera[0].xyz),-dot(n.xz,frame.camera[2].xz))*vec2f(.094,.29);
    let edge = smoothstep(.44,.5,max(abs(distorted.x-.5),abs(distorted.y-.5)));
    let sampleUV = clamp(mix(distorted,q,edge),vec2f(.002),vec2f(.998));
    let object = textureSampleLevel(reflected,loops,sampleUV,0.);
    let reflection = object.rgb + (1.-object.a)*sky(r)*.67;
    let drift = uv - vec2f(.13,.98)*t + wind;
    let f = grain(drift*.16,lod+.56).r + .47*grain(drift*.7,lod+2.8).r;
    let shore = (1.-smoothstep(.03,1.1,bottom))*.74;
    let foam = smoothstep(1.18,1.52, f+.91*wake+shore);
    let spec = pow(max(0.,dot(r,sun)),528.);
    let color = mix(light,reflection,fresnel)+vec3f(2.7,1.96,1.22)*spec*shade;
    return mix(color,vec3f(.91,1.04,1.1)*(.4+.6*shade),foam);
}
""";
}
