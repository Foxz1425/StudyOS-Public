// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app;

/**
 * StudyOS launch geometry. No Android dependency. Units: 390 x 844 content space, ms.
 * Mapped to the host viewport; initial icon position is calibrated from the system splash tile.
 * This class never fetches data, starts timers, or owns the app lifecycle.
 */
public final class StudyLaunchMotion {
    public interface Target {
        float x(float u, float layer);
        float y(float u, float layer);
        float markerU();
    }
    public static final int LINES = 8, SAMPLES = 160;
    public final float[][] xy = new float[LINES][(SAMPLES + 1) * 2];
    public final float[] alpha = new float[LINES], stroke = new float[LINES];
    public float tile, spine, gold, gradient, word, wordY, dotX, dotY, dotR, halo;
    public float join, fallback, header, title, clock, task, dock, hint;
    public boolean done;
    private static float mix(float a, float b, float t) {return a + (b-a)*t;}
    private static float unit(float t) {return Math.max(0f,Math.min(1f,t));}
    private static float ease(float a, float b, float time) {
        float t=unit((time-a)/(b-a));
        return t*t*t*(10f+t*(-15f+6f*t));
    }
    public void update(float elapsedMs, float readyAtMs, boolean reduced, Target goal) {
        // Latch readyAtMs and the destination at the first visible content frame.
        // A negative readyAtMs means the app is still waiting, not a scheduled delay.
        final float t=Math.max(0f,elapsedMs);
        boolean ready=readyAtMs>=0 && t>=readyAtMs;
        float duration= reduced ? 0f : (goal==null ? 150f : mix(150f,460f,ease(100,565,readyAtMs)));
        float q=ready ? (duration==0 ? 1 : unit((t-readyAtMs)/duration)) : 0;
        float intro=reduced?0f:Math.min(t,ready?readyAtMs:Float.MAX_VALUE);
        join=ease(0,.93f,q);
        fallback=goal==null||reduced?1f-ease(0,1,q):1;
        done=q>=1;
        float fold=ease(90,590,intro);
        float breath=(float)Math.sin(Math.max(0,intro-590)*.0024f)*ease(590,1150,intro);
        float vanish=1f-ease(0,.48f,q);
        tile=(1f-ease(35,248,intro))*vanish;
        spine=(1f-ease(100,266,intro))*vanish;
        gold=(1f-ease(80,270,intro))*vanish;
        gradient=Math.max(ease(0,435,intro),join);
        word=ease(132,428,intro)*vanish;
        wordY=mix(510,493,ease(115,480,intro))-7*(1-vanish);
        hint=ease(1400,1770,intro)*vanish;
        header=ease(.10f,.83f,q);
        title=ease(.19f,.87f,q);
        clock=ease(.30f,.90f,q);
        task=ease(.29f,.96f,q);
        dock=ease(.38f,1,q);
        for(int k=0;k<LINES;k++) {
            float j=k/7f;
            float f=ease(82+67*j,526+64*j,intro);
            float stretch=ease(118+75*j,560+80*j,intro);
            float w=mix(k==0||k==7?33:25,115-11*j,stretch);
            // Start with five visible page edges. Three hairlines emerge in the gaps.
            float initial=(k==1||k==3||k==5)?0f:1f;
            float gain=mix(initial,1-.087f*k,ease(115,332,intro));
            float a=k==0?1f:.93f-k*.079f;
            alpha[k]=mix(gain,a,join);
            stroke[k]=mix(mix(k==0||k==7?4.35f:2.3f,k==0?2.3f:1.45f-.088f*k,f),k==0?2.35f:1.49f-.094f*k,join);
            float p=k==0?0:k==7?29f:8f+(k-2)*3.5f;
            float center=mix(411.44f+1.32f*p,388+45*j+1.6f*breath,f);
            float rise=mix(10.56f,51-31*j+2.2f*breath,f);
            float jn=ease(.07f*j,.90f+.08f*j,q);
            for(int i=0;i<=SAMPLES;i++) {
                float u=i/(float)SAMPLES, v=2*u-1, z=Math.abs(v);
                float x=195+v*w;
                float y=center-rise*(2*z-z*z)+f*(13-6*j)*z*z*z;
                if (goal!=null && jn>0) {
                    x=mix(x,goal.x(u,j),jn);
                    y=mix(y,goal.y(u,j),jn);
                }
                xy[k][i*2]=x; xy[k][i*2+1]=y;
            }
        }
        float m=goal==null?.5f:unit(goal.markerU());
        float flight=ease(.04f,.89f,q);
        dotX=mix(195,goal==null?195:goal.x(m,0),flight);
        float y0=mix(393.75f,323f,fold)-2.7f*breath;
        dotY=mix(y0,goal==null?y0:goal.y(m,0),flight)-4.5f*4f*flight*(1f-flight);
        dotR=mix(5.8f+1.4f*fold,4.4f,flight);
        halo=mix(.11f*fold,.17f,flight);
    }
}
