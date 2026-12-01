import re,os
s=open(os.path.expanduser("~/Workspace/icicle-game/icicle-native/packages/core/native/ecs.cpp")).read()
pre='''
static char *M;  // where the Pages' memory begins
template <class T> struct P { u32 a; operator T *() const { return reinterpret_cast<T *>(M + a); } bool operator!() const { return !a; } };
template <class T> static inline T *at_(u32 a) { return reinterpret_cast<T *>(M + a); }
static inline u32 off_(const void *p) { return (u32)(static_cast<const char *>(p) - M); }
'''
def R(a,b,n=1):
    global s
    assert s.count(a)>=1,a
    s=s.replace(a,b)
R("using f64 = double;","using f64 = double;"+pre)
R("u32 *columns;","P<u32> columns;"); R("u32 *slots;     ","P<u32> slots;     ")
R("(*pairs)[2];","unused_;") if 0 else None
R("u32 kept, (*pairs)[2];","u32 kept; P<u32[2]> pairs;"); R("u32 gained, *slots;","u32 gained; P<u32> slots;")
R("Location **locations;","P<P<Location>> locations;"); R("Chunk *chunks;","P<Chunk> chunks;"); R("Archetype *archetypes;","P<Archetype> archetypes;")
R("freeTail, *free, freeMask;","freeTail; P<u32> free; u32 freeMask;"); R("u32 rows, *strides;","u32 rows; P<u32> strides;")
R("SpawnList *lists;","P<SpawnList> lists;"); R("Transition *transitions;","P<Transition> transitions;")
R("u32 dirtyCount, *dirty;","u32 dirtyCount; P<u32> dirty;"); R("u32 (*reals)[2], realCount;","P<u32[2]> reals; u32 realCount;")
R("  const f32 *parent;\n","  P<const f32> parent;\n"); R("stack[depth++] = {next, parent, below};","stack[depth++] = {next, {off_(parent)}, below};")
s=re.sub(r"reinterpret_cast<u32>\(",r"off_(",s)
head,rest=s.split("static Header &header()",1)
rest=re.sub(r"reinterpret_cast<(Header|f64|f32|u32) \*>\(",r"at_<\1>(",rest)
rest=rest
s=head+"static Header &header()"+rest
s=re.sub(r"\[\[clang::export_name\(.*?\)\]\] ","static ",s)
s=s.replace('extern "C" {','namespace {')
s+='''
static_assert(sizeof(Archetype)==64&&sizeof(Transition)==32&&sizeof(Header)==26*4&&sizeof(Visit)==12&&sizeof(SpawnList)==128);
#include <node.h>
#include "v8-fast-api-calls.h"
using namespace v8;
using A = const FunctionCallbackInfo<Value> &;
static i32 fp(Local<Value>, u32 a,u32 b,u32 c,u32 d,u32 e,u32 f,u32 g,u32 h,u32 i,u32 j,u32 k,u32 l){ return propagate(a,b,c,d,e,f,g,h,i,j,at_<Visit>(k),l); }
static u32 fr(Local<Value>, u32 a,u32 b,u32 c){ return replay(at_<u32>(a),b,c); }
static u32 fn(Local<Value>, u32 a,u32 b,u32 c,u32 d,u32 e,u32 f,u32 g,u32 h,u32 i,u32 j,u32 k,u32 l){ return a+l; }
static inline u32 w(A a,int i){ return a[i].As<Number>()->IsUint32()? a[i].As<Uint32>()->Value() : (u32)(int64_t)a[i].As<Number>()->Value(); }
static void sp(A a){ a.GetReturnValue().Set(fp({},w(a,0),w(a,1),w(a,2),w(a,3),w(a,4),w(a,5),w(a,6),w(a,7),w(a,8),w(a,9),w(a,10),w(a,11))); }
static void sr(A a){ a.GetReturnValue().Set(fr({},w(a,0),w(a,1),w(a,2))); }
static void sn(A a){ a.GetReturnValue().Set(w(a,0)+w(a,11)); }
static void bind(A a){ M=(char*)a[0].As<SharedArrayBuffer>()->GetBackingStore()->Data(); }
NODE_MODULE_INIT() {
  Isolate *iso = Isolate::GetCurrent();
  static const CFunction cp=CFunction::Make(fp), cr=CFunction::Make(fr), cn=CFunction::Make(fn);
  auto set=[&](const char*n,FunctionCallback f,const CFunction*c){
    auto t=FunctionTemplate::New(iso,f,{},{},0,ConstructorBehavior::kThrow,SideEffectType::kHasSideEffect,c);
    exports->Set(context,String::NewFromUtf8(iso,n).ToLocalChecked(),t->GetFunction(context).ToLocalChecked()).Check(); };
  set("bind",bind,nullptr); set("propagate",sp,&cp); set("replay",sr,&cr); set("nop",sn,&cn);
}
'''
s=re.sub(r"\bLocal\b(?!<)","Loc",s)
open("ecs-native.cpp","w").write(s)
