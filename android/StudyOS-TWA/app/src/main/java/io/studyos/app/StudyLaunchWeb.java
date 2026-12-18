// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app;

/**
 * Read-only JavaScript probes for the launch handover. They rely only on the web classroom module
 * already shipped in production (classroomInspect + geometryForTest) and the existing rendered
 * canvas element, so no server change is required. The probe never writes study data.
 */
final class StudyLaunchWeb {

    private StudyLaunchWeb() {}

    /** Installed once per page; exposes a synchronous, allocation-light geometry probe. */
    static final String INSTALL_JS =
            "(function(){try{"
                    + "if(typeof window.__studyosLaunchProbe==='function'"
                    + "||window.__studyosLaunchProbePending===true)return;"
                    + "window.__studyosLaunchProbePending=true;"
                    + "window.__studyosLaunchProbeInstalled=true;window.__studyosLaunchProbe=null;"
                    + "var url=location.origin+'/js/classroom/classroom-visual.js';"
                    + "import(url).then(function(m){"
                    + "if(!m||typeof m.classroomInspect!=='function'"
                    + "||typeof m.geometryForTest!=='function'){"
                    + "window.__studyosLaunchProbePending=false;return;}"
                    + "function subjectIndex(text){"
                    + "var t=String(text||'').trim();"
                    + "if(t==='语文')return 0;if(t==='数学')return 1;if(t==='英语')return 2;"
                    + "if(t==='物理')return 3;if(t==='化学')return 4;if(t==='生物')return 5;"
                    + "if(t.indexOf('语文')>=0)return 0;if(t.indexOf('数学')>=0)return 1;"
                    + "if(t.indexOf('英语')>=0||t.indexOf('外语')>=0)return 2;"
                    + "if(t.indexOf('物理')>=0)return 3;if(t.indexOf('化学')>=0)return 4;"
                    + "if(t.indexOf('生物')>=0)return 5;return 1;"
                    + "}"
                    + "window.__studyosLaunchProbe=function(){try{"
                    + "var fail=function(r){window.__studyosLaunchProbeReason=r;return null;};"
                    + "var d=document,path=location.pathname||'/';"
                    + "if(/^\\/(login|register|link|forgot-password|reset-password)(\\/|$)/.test(path))return fail('auth');"
                    + "var exp=d.querySelector('.sf-experience');if(!exp)return fail('noExperience');"
                    + "if((exp.dataset.sfView||'today')!=='today')return fail('notHomeView');"
                    + "var snap=window.StudyOSClassroomSnapshot;"
                    + "if(!snap||typeof snap!=='object')return fail('noSnapshot');"
                    + "var kind=snap.kind;"
                    + "if(kind==='afterSchool'||kind==='noClass'||kind==='unknown'"
                    + "||kind==='expired')return fail('terminal');"
                    + "var stage=exp.querySelector('[data-sf=\"stage\"]');if(!stage)return fail('noStage');"
                    + "var sr=stage.getBoundingClientRect();"
                    + "if(!(sr.width>40&&sr.height>40))return fail('stageSize');"
                    + "if(!(window.innerWidth>0&&window.innerHeight>0))return fail('viewport');"
                    + "var info=null;"
                    + "for(var id=1;id<=16&&!info;id++){var cur=null;"
                    + "try{cur=m.classroomInspect(id);}catch(e){}if(cur)info=cur;}"
                    + "if(!info)return fail('noController');"
                    + "if(info.reduced)return fail('reduced');"
                    + "if(Math.abs(info.page||0)>0.01||(info.expand||0)>0.01)return fail('moving');"
                    + "if(info.planType!=='lesson'&&info.planType!=='circle')return fail('transition');"
                    + "var phase=Number(info.planPhase),q=Number(info.planQ);"
                    + "if(!isFinite(phase)||!isFinite(q))return fail('nonfinite');"
                    + "var subject=0;"
                    + "if(info.planType==='lesson'){var el=exp.querySelector('[data-sf=\"smallNameFirst\"]');"
                    + "subject=subjectIndex(el?el.textContent:'');}"
                    + "return {v:1,planType:info.planType,subject:subject,q:q,phase:phase,"
                    + "p0:Number(snap.progressStartMs)||0,p1:Number(snap.progressEndMs)||0,"
                    + "stage:[sr.left,sr.top,sr.width,sr.height],"
                    + "vw:window.innerWidth,vh:window.innerHeight,leader:info.planType==='lesson'};"
                    + "}catch(e){return fail('exception');}};"
                    + "window.__studyosLaunchProbePending=false;"
                    + "}).catch(function(){window.__studyosLaunchProbePending=false;});"
                    + "}catch(e){}})()";

    static final String READ_JS =
            "(function(){try{var f=window.__studyosLaunchProbe;"
                    + "if(typeof f!=='function')return {v:0};var t=f();"
                    + "return t||{v:-1,reason:window.__studyosLaunchProbeReason||'unknown'};}"
                    + "catch(e){return {v:-1};}})()";

    static final String HIDE_CANVAS_JS =
            "(function(){try{var c=document.querySelector('.sf-experience [data-sf=\"strings\"]');"
                    + "if(c)c.style.visibility='hidden';}catch(e){}})()";

    static final String SHOW_CANVAS_JS =
            "(function(){try{var c=document.querySelector('.sf-experience [data-sf=\"strings\"]');"
                    + "if(c)c.style.removeProperty('visibility');}catch(e){}})()";
}
