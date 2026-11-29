(function(){var T=__TENANT__,H=__HEADER__,P=["/apps/commerce/admin/","/apps/commerce/auth/"],K="onebiz-tenant",S="onebiz.admin-tenant",f=window.fetch;
function nameOf(p){var i=p.indexOf("=");var k=i<0?p:p.slice(0,i);try{k=decodeURIComponent(k.replace(/\+/g," "));}catch(e){}return k.toLowerCase();}
var q=location.search.charAt(0)==="?"?location.search.slice(1):location.search,parts=q===""?[]:q.split("&"),rest=[],launched=false,i;
for(i=0;i<parts.length;i++){if(nameOf(parts[i])===K){launched=true;}else{rest.push(parts[i]);}}
function url(add){var r=rest.slice();if(add!==undefined){r.push(K+"="+encodeURIComponent(add));}return location.pathname+(r.length?"?"+r.join("&"):"")+location.hash;}
var relaunch;
if(launched){
try{sessionStorage.setItem(S,T);}catch(e){}
try{history.replaceState(history.state,"",url());}catch(e){}
}else{
try{var s=sessionStorage.getItem(S);if(s!==null&&s!==T){relaunch=s;}else{sessionStorage.setItem(S,T);}}catch(e){}
}
if(relaunch!==undefined){try{if(window.stop){window.stop();}}catch(e){}location.replace(url(relaunch));return;}
window.fetch=function(input,init){try{var isReq=typeof Request!=="undefined"&&input instanceof Request;
var u=new URL(isReq?input.url:String(input),location.href);
if(u.origin===location.origin&&P.some(function(p){return u.pathname.indexOf(p)===0;})){
var h=new Headers(init&&init.headers?init.headers:(isReq?input.headers:undefined));h.set(H,T);
init=Object.assign({},init,{headers:h});}}catch(e){}
return f.call(this,input,init);};})();
