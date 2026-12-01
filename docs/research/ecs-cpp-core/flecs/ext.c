#include "../src/flecs.h"
typedef struct{float a[12];}T48; typedef struct{float a[12];}G48; typedef struct{float x,y,z;}V12;
static ecs_world_t*w; static ecs_entity_t T,G,V,tag[12]; static ecs_query_t*qm,*qp,*qv; static ecs_iter_t it; static int which;
static ecs_entity_t comp(const char*n,int s){ecs_component_desc_t d={0};d.entity=ecs_entity(w,{.name=n});d.type.size=s;d.type.alignment=4;return ecs_component_init(w,&d);}
void x_init(void){w=ecs_init();T=comp("T",48);G=comp("G",48);V=comp("V",12);for(int i=0;i<12;i++)tag[i]=ecs_new(w);
 qm=ecs_query(w,{.terms={{T},{V}},.cache_kind=EcsQueryCacheAuto});qp=ecs_query(w,{.terms={{T},{G}},.cache_kind=EcsQueryCacheAuto});qv=ecs_query(w,{.terms={{V}},.cache_kind=EcsQueryCacheAuto});}
static int out[4];int*x_out(void){return out;}
void x_begin(int q){which=q;it=ecs_query_iter(w,q==0?qm:q==1?qp:qv);}
int x_next(void){if(!ecs_query_next(&it))return 0;out[0]=(int)ecs_field_w_size(&it,which==2?12:48,0);out[1]=which==2?0:(int)ecs_field_w_size(&it,which==0?12:48,1);out[2]=(int)it.entities;return it.count;}
static ecs_world_t*st;
static float buf[16];float*x_buf(void){return buf;}
/* one spawn with its values in buf, tags in bits; deferred */
void x_spawn(int bits){ecs_entity_t e=ecs_new(st);ecs_set_id(st,e,T,48,buf);ecs_set_id(st,e,V,12,buf+12);ecs_add_id(st,e,G);for(int b=0;b<12;b++)if(bits&(1<<b))ecs_add_id(st,e,tag[b]);}
void x_delete(unsigned lo,unsigned hi){ecs_delete(st,((ecs_entity_t)hi<<32)|lo);}
void x_tag(unsigned lo,unsigned hi){ecs_entity_t e=((ecs_entity_t)hi<<32)|lo;if(ecs_has_id(w,e,tag[11]))ecs_remove_id(st,e,tag[11]);else ecs_add_id(st,e,tag[11]);}
/* commands recorded by JS in one buffer: op,(bits,15 floats)|(lo,hi) */
static int cmds[4000000];int*x_cmds(void){return cmds;}
void x_run(int n){ecs_readonly_begin(w,false);st=ecs_get_stage(w,0);for(int i=0;i<n;){if(cmds[i]==0){x_delete(cmds[i+1],cmds[i+2]);i+=3;}else if(cmds[i]==2){x_tag(cmds[i+1],cmds[i+2]);i+=3;}else{for(int k=0;k<15;k++)((int*)buf)[k]=cmds[i+2+k];x_spawn(cmds[i+1]);i+=17;}}ecs_readonly_end(w);}
