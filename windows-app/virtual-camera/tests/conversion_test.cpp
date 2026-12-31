#include "../src/SharedFrameReader.h"
#include <cstdio>
#include <cstring>
#include <vector>
using namespace taycam;
static int fails=0;
void check(const char* n,bool ok){ printf("%s: %s\n",n,ok?"OK":"FAIL"); if(!ok)fails++; }
int main(){
 const uint32_t W=64,H=48;
 std::vector<uint8_t> nv12(W*H*3/2), rgb(W*H*4);
 // preto limitado Y=16 UV=128
 memset(nv12.data(),16,W*H); memset(nv12.data()+W*H,128,W*H/2);
 ConvertNv12ToRgb32BottomUp(nv12.data(),W,H,rgb.data());
 check("preto->RGB ~0", rgb[0]<3&&rgb[1]<3&&rgb[2]<3);
 // branco Y=235 UV=128
 memset(nv12.data(),235,W*H);
 ConvertNv12ToRgb32BottomUp(nv12.data(),W,H,rgb.data());
 check("branco->RGB ~255", rgb[0]>250&&rgb[1]>250&&rgb[2]>250);
 // vermelho BT709 limited aprox Y=63 U=102 V=240
 memset(nv12.data(),63,W*H);
 for(size_t i=W*H;i<nv12.size();i+=2){nv12[i]=102;nv12[i+1]=240;}
 ConvertNv12ToRgb32BottomUp(nv12.data(),W,H,rgb.data());
 printf("vermelho BGR=%d,%d,%d\n",rgb[0],rgb[1],rgb[2]);
 check("vermelho dominante", rgb[2]>200&&rgb[1]<60&&rgb[0]<60);
 // zero NV12 = verde (sintoma)
 memset(nv12.data(),0,nv12.size());
 ConvertNv12ToRgb32BottomUp(nv12.data(),W,H,rgb.data());
 printf("zero BGR=%d,%d,%d\n",rgb[0],rgb[1],rgb[2]);
 check("zero vira verde (sintoma)", rgb[1]>50&&rgb[0]==0&&rgb[2]==0);
 // quadro de espera
 std::vector<uint8_t> wait(1920*1080*3/2), wrgb(1920*1080*4);
 GenerateWaitingFrameNv12(wait.data(),1920,1080);
 check("espera fundo Y=24", wait[0]==24);
 check("espera UV=128", wait[1920*1080]==128);
 bool hasText=false; for(size_t i=0;i<1920*1080;i++) if(wait[i]==235) hasText=true;
 check("espera tem texto", hasText);
 ConvertNv12ToRgb32BottomUp(wait.data(),1920,1080,wrgb.data());
 printf("espera RGB canto=%d,%d,%d\n",wrgb[0],wrgb[1],wrgb[2]);
 check("espera escura nao verde", wrgb[0]<40&&wrgb[1]<40&&wrgb[2]<40);
 // scale 1080p->720p vermelho
 std::vector<uint8_t> src(1920*1080*3/2), dst(1280*720*3/2);
 memset(src.data(),63,1920*1080);
 for(size_t i=1920*1080;i<src.size();i+=2){src[i]=102;src[i+1]=240;}
 ScaleNv12(src.data(),1920,1080,dst.data(),1280,720);
 check("scale Y preserva", dst[0]==63);
 check("scale UV preserva", dst[1280*720]==102&&dst[1280*720+1]==240);
 printf(fails?"FALHAS %d\n":"TODOS OK\n",fails);
 return fails?1:0;
}
