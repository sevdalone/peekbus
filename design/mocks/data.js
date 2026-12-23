const ic=(n,s=16)=>`<i data-lucide="${n}" style="width:${s}px;height:${s}px"></i>`;
const R=[['PaymentGatewayTimeout','MaxDeliveryCountExceeded'],['InvalidCurrency','ValidationFailed'],['PaymentGatewayTimeout','MaxDeliveryCountExceeded'],['CustomerNotFound','ValidationFailed'],['PaymentGatewayTimeout','MaxDeliveryCountExceeded'],['PaymentGatewayTimeout','TTLExpiredException']];
const subj=['OrderPlaced','OrderPlaced','OrderAmended','OrderPlaced','OrderCancelled','OrderPlaced'];
const msgs=Array.from({length:24},(_,i)=>{const h=((i*7919+48271)*2654435761>>>0).toString(16).padStart(8,'0');const s=41-i*3.7;const t=new Date(Date.UTC(2026,2,12,14,32,0)+s*1000);
return{seq:88412-i*3,time:t.toISOString().slice(11,23),subject:subj[i%6],order:`ORD-${70418-i*7}`,corr:h.slice(0,4)+'-'+h.slice(4),err:R[i%6][0],reason:R[i%6][1],n:R[i%6][1][0]=='M'?10:R[i%6][1][0]=='V'?1:4,size:(1.2+((i*37)%19)/10).toFixed(1)+' KB'}});
