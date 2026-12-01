/* kind:n:rows[:k] variant threads */
#include "../src/flecs.h"
#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>
typedef struct { float t[4], q[4], s[4]; } Transform;   /* 48 bytes, as Icicle's column */
typedef struct { float m[12]; } Global;                 /* 3x4, row major */
typedef struct { float x, y, z; } Vel;
typedef struct { float x; } Heavy;
ECS_COMPONENT_DECLARE(Transform); ECS_COMPONENT_DECLARE(Global); ECS_COMPONENT_DECLARE(Vel); ECS_COMPONENT_DECLARE(Heavy);
static ecs_entity_t tags[12];
static char kind[16]; static int N, R, K; static const char *variant; static int threads;
static ecs_world_t *W; static ecs_query_t *qcount;

static inline void local(const Transform *T, float *g) {
  double x=T->q[0],y=T->q[1],z=T->q[2],w=T->q[3],a=T->s[0],b=T->s[1],c=T->s[2];
  g[0]=(1-2*(y*y+z*z))*a; g[1]=2*(x*y-w*z)*b; g[2]=2*(x*z+w*y)*c; g[3]=T->t[0];
  g[4]=2*(x*y+w*z)*a; g[5]=(1-2*(x*x+z*z))*b; g[6]=2*(y*z-w*x)*c; g[7]=T->t[1];
  g[8]=2*(x*z-w*y)*a; g[9]=2*(y*z+w*x)*b; g[10]=(1-2*(x*x+y*y))*c; g[11]=T->t[2];
}
static inline void compose(const float *p, const Transform *T, float *g) {
  float l[12]; local(T,l);
  for (int r=0;r<3;r++) { const float *a=p+r*4;
    for (int c=0;c<4;c++) g[r*4+c]=(float)((double)a[0]*l[c]+(double)a[1]*l[4+c]+(double)a[2]*l[8+c]+(c==3?a[3]:0)); }
}
static void Move(ecs_iter_t *it) {
  Transform *t=ecs_field(it,Transform,0); const Vel *v=ecs_field(it,Vel,1);
  for (int i=0;i<it->count;i++) { t[i].t[0]+=v[i].x*0.016; t[i].t[1]+=v[i].y*0.016; }
}
static void Flat(ecs_iter_t *it) {
  const Transform *t=ecs_field(it,Transform,0); Global *g=ecs_field(it,Global,1);
  for (int i=0;i<it->count;i++) local(&t[i],g[i].m);
}
static void FlatDetect(ecs_iter_t *it) {
  while (ecs_iter_next(it)) { if (!ecs_iter_changed(it)) { ecs_iter_skip(it); continue; } Flat(it); }
}
static void Cascade(ecs_iter_t *it) {
  const Transform *t=ecs_field(it,Transform,0); Global *g=ecs_field(it,Global,1); const Global *p=ecs_field(it,Global,2);
  if (!p) for (int i=0;i<it->count;i++) local(&t[i],g[i].m);
  else for (int i=0;i<it->count;i++) compose(p->m,&t[i],g[i].m);
}
static void CascadeDetect(ecs_iter_t *it) {
  while (ecs_iter_next(it)) { if (!ecs_iter_changed(it)) { ecs_iter_skip(it); continue; } Cascade(it); }
}
/* Parent storage: the parent's matrix through ecs_get, as the manual advises */
static void Par(ecs_iter_t *it) {
  const Transform *t=ecs_field(it,Transform,0); Global *g=ecs_field(it,Global,1); const EcsParent *p=ecs_field(it,EcsParent,2);
  for (int i=0;i<it->count;i++) compose(ecs_get(it->world,p[i].value,Global)->m,&t[i],g[i].m);
}
static ecs_query_t *qdepth; static int maxdepth;
/* as the manual: one depth at a time */
static void ParDepths(ecs_iter_t *it) {
  for (int d=1;d<=maxdepth;d++) { ecs_iter_t q=ecs_query_iter(it->world,qdepth); ecs_iter_set_group(&q,d); while (ecs_query_next(&q)) Par(&q); }
}
static void Nop(ecs_iter_t *it) { (void)it; }
/* each root places its own subtree */
static void sub(ecs_world_t *w, ecs_entity_t e, const float *m) {
  ecs_iter_t c=ecs_children(w,e);
  while (ecs_children_next(&c)) for (int i=0;i<c.count;i++) {
    const Transform *t=ecs_get(w,c.entities[i],Transform); Global *g=ecs_get_mut(w,c.entities[i],Global);
    compose(m,t,g->m); sub(w,c.entities[i],g->m); }
}
static void Roots(ecs_iter_t *it) {
  const Transform *t=ecs_field(it,Transform,0); Global *g=ecs_field(it,Global,1);
  for (int i=0;i<it->count;i++) { local(&t[i],g[i].m); sub(it->world,it->entities[i],g[i].m); }
}
static void HeavyRun(ecs_iter_t *it) {
  Heavy *h=ecs_field(it,Heavy,0);
  for (int i=0;i<it->count;i++) { if (h[i].x==0) continue; double x=h[i].x; for (int k=0;k<600000;k++) x=x*0.999999+0.0000011; h[i].x=(float)x; }
}
static ecs_entity_t spawn(ecs_world_t *w, const Transform *t, const Vel *v, int bits) {
  ecs_entity_t e=ecs_new(w); ecs_set_ptr(w,e,Transform,t); ecs_add(w,e,Global); if (v) ecs_set_ptr(w,e,Vel,v);
  for (int b=0;b<12;b++) if (bits&(1<<b)) ecs_add_id(w,e,tags[b]);
  return e;
}
#define TR(X,Y,Z) ((Transform){{X,Y,Z,0},{0,0,0,1},{1,1,1,0}})
static void spawn_all(ecs_world_t *w) {
  int flat=!strncmp(kind,"flat",4), a=flat?1:N, r=flat?N:R;
  for (int i=0;i<a;i++) for (int j=0;j<r;j++) { Transform t=TR(j,i,0); Vel v={i%7,1,0}; spawn(w,&t,&v,flat?0:i); }
}
static void Churn(ecs_iter_t *it) {
  while (ecs_iter_next(it)) for (int i=0;i<it->count;i++) ecs_delete(it->stage,it->entities[i]);
  spawn_all(it->stage);
}
static void ChurnSliced(ecs_iter_t *it) {
  const Vel *v=ecs_field(it,Vel,0);
  for (int i=0;i<it->count;i++) { ecs_entity_t e=it->entities[i]; ecs_delete(it->stage,e); Transform t=TR(0,0,0); Vel n={v[i].x,1,0}; spawn(it->stage,&t,&n,(uint32_t)e%300); }
}
static void Toggle(ecs_iter_t *it) {
  int on=ecs_table_has_id(W,it->table,tags[11]);
  for (int i=0;i<it->count;i++) { if (on) ecs_remove_id(it->stage,it->entities[i],tags[11]); else ecs_add_id(it->stage,it->entities[i],tags[11]); }
}
static long nrep;
/* by count: new ids precede the freed ones here, so ids divisible by K would run out */
static void Some(ecs_iter_t *it) {
  const Vel *v=ecs_field(it,Vel,0);
  for (int i=0;i<it->count;i++) { ecs_entity_t e=it->entities[i]; static unsigned ctr; if (ctr++%K) continue; nrep++; ecs_delete(it->stage,e); Transform t=TR(0,0,0); Vel n={v[i].x,1,0}; spawn(it->stage,&t,&n,(int)(v[i].x*40)); }
}
/* 4.2 asserts on ecs_new in a multi-threaded system: the slices delete and queue what to make, one system makes it */
static struct { int n; struct { float x; int bits; } r[200000]; } *reqs;
static void SomeQ(ecs_iter_t *it) {
  const Vel *v=ecs_field(it,Vel,0); int s=ecs_stage_get_id(it->stage); int all=kind[0]=='c';
  for (int i=0;i<it->count;i++) { ecs_entity_t e=it->entities[i]; if (!all&&(uint32_t)e%K) continue; ecs_delete(it->stage,e); int n=reqs[s].n++; reqs[s].r[n].x=v[i].x; reqs[s].r[n].bits=all?(uint32_t)e%300:(int)(v[i].x*40); }
}
static void SpawnQ(ecs_iter_t *it) {
  for (int s=0;s<(threads>1?threads:1);s++) { for (int i=0;i<reqs[s].n;i++) { Transform t=TR(0,0,0); Vel n={reqs[s].r[i].x,1,0}; spawn(it->stage,&t,&n,reqs[s].r[i].bits); } reqs[s].n=0; }
}
/* the fastest Flecs has: an immediate system, delete everything, one bulk call per table */
static Transform *bt; static Vel *bv;
static void ChurnBulk(ecs_iter_t *it) {
  ecs_delete_with(it->world,ecs_id(Vel));
  for (int i=0;i<N;i++) { for (int j=0;j<R;j++) { bt[j]=TR(j,i,0); bv[j]=(Vel){i%7,1,0}; }
    ecs_bulk_desc_t d={.count=R,.ids={ecs_id(Transform),ecs_id(Vel),ecs_id(Global)},.data=(void*[]){bt,bv,0}}; int k=3;
    for (int b=0;b<12;b++) if (i&(1<<b)) d.ids[k++]=tags[b];
    void *data[16]={bt,bv}; d.data=data; ecs_bulk_init(it->world,&d); }
}
static ecs_entity_t child(ecs_entity_t parent, const Transform *t) {
  ecs_entity_t e=ecs_new(W);
  if (variant[0]=='P') ecs_set(W,e,EcsParent,{parent}); else ecs_add_pair(W,e,EcsChildOf,parent);
  ecs_set_ptr(W,e,Transform,t); ecs_add(W,e,Global); return e;
}
static int is(const char *s) { return !strcmp(kind,s); }
static void sys(const char *name, ecs_iter_action_t cb, ecs_iter_action_t run, int mt, ecs_entity_t phase, ecs_query_desc_t q) {
  ecs_system(W,{ .entity=ecs_entity(W,{.name=name}), .phase=phase, .query=q, .callback=cb, .run=run, .multi_threaded=mt });
}
int bench_init(const char *load, const char *var, int nthreads) {
  K=1; R=1; sscanf(load,"%15[^:]:%d:%d:%d",kind,&N,&R,&K); variant=var; threads=nthreads;
  W=ecs_init();
  ECS_COMPONENT_DEFINE(W,Transform); ECS_COMPONENT_DEFINE(W,Global); ECS_COMPONENT_DEFINE(W,Vel); ECS_COMPONENT_DEFINE(W,Heavy);
  for (int i=0;i<12;i++) tags[i]=ecs_new(W);
  int tree=is("tree")||is("treestill")||is("wide"), still=is("flatstill")||is("treestill");
  if (tree) {
    int roots=is("wide")?20:N/10;
    for (int i=0;i<roots;i++) { Transform t=TR(0,0,0); Vel v={i%7,1,0}; ecs_entity_t p=spawn(W,&t,&v,0), root=p;
      int k=is("wide")?N/20:10;
      for (int j=1;j<k;j++) { Transform c=TR(is("wide")?j%10:j,1,0); ecs_entity_t e=child(is("wide")?root:p,&c); p=e; } }
  } else if (is("heavy")||is("heavymix")) {
    int own=is("heavy");
    for (int i=0;i<8;i++) { ecs_entity_t e=spawn(W,&TR(0,0,0),&(Vel){1,1,0},0); ecs_set(W,e,Heavy,{1}); }
    for (int i=0;i<N;i++) { ecs_entity_t e=spawn(W,&TR(i,0,0),&(Vel){1,1,0},0); if (!own) ecs_set(W,e,Heavy,{0}); }
  } else spawn_all(W);
  ecs_query_desc_t two={.terms={{.id=ecs_id(Transform),.inout=EcsInOut},{.id=ecs_id(Vel),.inout=EcsIn}}};
  ecs_query_desc_t vq={.terms={{.id=ecs_id(Vel),.inout=EcsIn}}};
  if (!still) sys("Move",Move,0,1,EcsOnUpdate,two);
  if (is("heavy")||is("heavymix")) sys("Heavy",HeavyRun,0,1,EcsOnUpdate,(ecs_query_desc_t){.terms={{.id=ecs_id(Heavy)}}});
  int q=variant[0]=='q';
  if (q) reqs=calloc(threads>1?threads:1,sizeof *reqs);
  if (is("cmd")&&variant[0]=='b') { bt=malloc(R*sizeof *bt); bv=malloc(R*sizeof *bv); ecs_system(W,{.entity=ecs_entity(W,{.name="Churn"}),.phase=EcsOnUpdate,.callback=ChurnBulk,.immediate=true}); }
  else if (is("cmd")) sys("Churn",0,Churn,0,EcsOnUpdate,vq);
  if (is("cmds")) sys("ChurnSliced",q?SomeQ:ChurnSliced,0,q,EcsOnValidate,vq);
  if (is("tog")) sys("Toggle",Toggle,0,1,EcsOnValidate,vq);
  if (is("some")) sys("Some",q?SomeQ:Some,0,q,EcsOnValidate,vq);
  if (q) ecs_system(W,{.entity=ecs_entity(W,{.name="SpawnQ"}),.phase=EcsOnValidate,.callback=SpawnQ});
  ecs_query_desc_t tg={.terms={{.id=ecs_id(Transform),.inout=EcsIn},{.id=ecs_id(Global),.inout=EcsOut}}};
  if (!tree) { if (still) { tg.flags=EcsQueryDetectChanges; tg.cache_kind=EcsQueryCacheAuto; sys("Place",0,FlatDetect,1,EcsPreStore,tg); } else sys("Place",Flat,0,1,EcsPreStore,tg); }
  else if (!strcmp(variant,"C")) {
    tg.terms[2]=(ecs_term_t){.id=ecs_id(Global),.inout=EcsIn,.src.id=EcsCascade,.oper=EcsOptional};
    if (still) { tg.flags=EcsQueryDetectChanges; tg.cache_kind=EcsQueryCacheAuto; sys("Place",0,CascadeDetect,0,EcsPreStore,tg); } else sys("Place",Cascade,0,0,EcsPreStore,tg);
  } else if (!strcmp(variant,"Cr")||!strcmp(variant,"Pr")) { tg.terms[2]=(ecs_term_t){.id=ecs_id(Vel),.inout=EcsInOutNone}; sys("Place",Roots,0,1,EcsPreStore,tg); }
  else { /* P: one thread, grouped by depth; Pd: every depth on all threads, a barrier between */
    ecs_query_desc_t r=tg; r.terms[2]=(ecs_term_t){.id=ecs_id(Vel),.inout=EcsInOutNone};
    int mt=!strcmp(variant,"Pd");
    sys("PlaceRoots",Flat,0,mt,EcsPreStore,r);
    if (!mt) { tg.terms[2]=(ecs_term_t){.id=ecs_id(EcsParent),.inout=EcsIn}; tg.group_by=EcsParentDepth; tg.cache_kind=EcsQueryCacheAuto; qdepth=ecs_query_init(W,&tg); maxdepth=is("wide")?1:9; ecs_system(W,{.entity=ecs_entity(W,{.name="Place"}),.phase=EcsPreStore,.callback=ParDepths}); }
    else for (int d=1;d<=(is("wide")?1:9);d++) { char nm[32];
      snprintf(nm,32,"Barrier%d",d); ecs_system(W,{.entity=ecs_entity(W,{.name=nm}),.phase=EcsPreStore,.callback=Nop});
      ecs_query_desc_t q=tg; q.terms[2]=(ecs_term_t){.id=ecs_id(EcsParent),.inout=EcsIn}; q.terms[3]=(ecs_term_t){.id=ecs_value_pair(EcsParentDepth,d),.inout=EcsInOutNone}; q.cache_kind=EcsQueryCacheAuto;
      snprintf(nm,32,"Place%d",d); sys(strdup(nm),Par,0,1,EcsPreStore,q); }
  }
#ifndef NOTHREADS
  if (threads>1) ecs_set_threads(W,threads);
#endif
  qcount=ecs_query(W,{.terms={{.id=ecs_id(Global)}},.cache_kind=EcsQueryCacheAuto});
  return 0;
}
void bench_step(void) { ecs_progress(W,1.0f/60); }
static double sums[4];
double *bench_sum(void) { sums[0]=sums[1]=sums[2]=sums[3]=0; ecs_iter_t it=ecs_query_iter(W,qcount);
  while (ecs_query_next(&it)) { const Global *g=ecs_field(&it,Global,0); for (int i=0;i<it.count;i++) { sums[0]++; sums[1]+=g[i].m[3]; sums[2]+=g[i].m[7]; sums[3]+=g[i].m[0]+g[i].m[5]+g[i].m[10]; } } return sums; }
#ifndef NOMAIN
static double now(void) { struct timespec t; clock_gettime(CLOCK_MONOTONIC,&t); return t.tv_sec*1e3+t.tv_nsec/1e6; }
static int cmp(const void*a,const void*b){ double d=*(double*)a-*(double*)b; return d<0?-1:d>0; }
int main(int c,char**v) {
  (void)c; bench_init(v[1],v[2],atoi(v[3]));
  if (c>4) { for (int i=0;i<atoi(v[4]);i++) bench_step(); double*s=bench_sum(); if(is("some")){int m=0;ecs_iter_t it=ecs_query_iter(W,qcount);while(ecs_query_next(&it))for(int i=0;i<it.count;i++)m+=(uint32_t)it.entities[i]%K==0;printf("match %d rep/step %ld ",m,nrep/atoi(v[4]));} printf("%.0f %.6g %.6g %.6g\n",s[0],s[1],s[2],s[3]); return 0; }
  double end=now()+1200; int n=0; while (now()<end||n<60) { bench_step(); n++; }
  static double T[200]; for (int i=0;i<200;i++) { double t=now(); bench_step(); T[i]=now()-t; }
  qsort(T,200,8,cmp); printf("%.4f\n",T[100]); fflush(stdout); _Exit(0);
}
#endif
