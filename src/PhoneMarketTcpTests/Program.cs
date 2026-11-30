using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

int checks=0;void Check(bool value,string label){checks++;if(!value)throw new Exception(label);}
string directory=Path.GetFullPath(args.ElementAtOrDefault(0)??Path.Combine("work","contact-tcp-"+Guid.NewGuid().ToString("N")));Directory.CreateDirectory(directory);
string dll=Path.GetFullPath(args.ElementAtOrDefault(1)??"outputs/NightStudServer/Server/bin/Release/net10.0/NightStud.Server.dll");
string dotnet=Environment.GetEnvironmentVariable("RUNNER_DOTNET")??Path.GetFullPath("work/server-tools/dotnet/dotnet.exe");
var portProbe=new TcpListener(IPAddress.Loopback,0);portProbe.Start();int port=((IPEndPoint)portProbe.LocalEndpoint).Port;portProbe.Stop();string address="http://127.0.0.1:"+port;
using var http=new HttpClient{BaseAddress=new(address),Timeout=TimeSpan.FromSeconds(5)};Process? server=null;var log=new ConcurrentQueue<string>();
async Task Start(){
 var info=new ProcessStartInfo(dotnet){UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=directory,RedirectStandardOutput=true,RedirectStandardError=true};info.ArgumentList.Add(dll);
 foreach(string key in info.Environment.Keys.Where(k=>k.StartsWith("NIGHTSTUD_",StringComparison.Ordinal)||k=="SERVER_PORT"||k=="ASPNETCORE_URLS").ToArray())info.Environment.Remove(key);
 info.Environment["ASPNETCORE_URLS"]=address;info.Environment["NIGHTSTUD_DATA_DIR"]=directory;info.Environment["NIGHTSTUD_LOG_DIR"]=Path.Combine(directory,"logs");info.Environment["NIGHTSTUD_SCHEME"]="http";
 server=Process.Start(info)!;server.OutputDataReceived+=(_,e)=>{if(e.Data!=null)log.Enqueue(e.Data);};server.ErrorDataReceived+=(_,e)=>{if(e.Data!=null)log.Enqueue(e.Data);};server.BeginOutputReadLine();server.BeginErrorReadLine();
 for(int n=0;n<100;n++){try{if((await http.GetAsync("health")).IsSuccessStatusCode)return;}catch(HttpRequestException){}await Task.Delay(50);}throw new Exception("server start: "+string.Join("\n",log));
}
async Task Stop(){if(server!=null){if(!server.HasExited){server.Kill(true);await server.WaitForExitAsync();}server.Dispose();server=null;}}
async Task<JsonElement> Request(string path,object body){using var response=await http.PostAsJsonAsync(path,body);string text=await response.Content.ReadAsStringAsync();Check(response.IsSuccessStatusCode,path+": "+text);using var json=JsonDocument.Parse(text);return json.RootElement.Clone();}
async Task<Peer> Login(string user){var result=await Request("api/auth/login",new{username=user,password="contact-test-password"});return await Peer.Connect(address,result.GetProperty("token").GetString()!,result.GetProperty("playerId").GetString()!);}
Peer? a=null,b=null,c=null;
try{
 await Start();foreach(string user in new[]{"tcp_contact_a","tcp_contact_b","tcp_contact_c"})await Request("api/auth/register",new{username=user,password="contact-test-password",name=user});
 a=await Login("tcp_contact_a");b=await Login("tcp_contact_b");c=await Login("tcp_contact_c");
 var sent=await a.Do("contactSend",new(){["target"]=b.Id,["text"]="真实连接的私信"});Check(sent.GetProperty("ok").GetBoolean(),"real TCP private send");await b.Wait(f=>f.GetProperty("type").GetString()=="contactMessage");Check(c.Count("contactMessage")==0,"real third socket receives no private data");
 await b.DisposeAsync();b=null;var offline=await a.Do("contactSend",new(){["target"]=a.Last("contactMessage").GetProperty("message").GetProperty("recipient").GetString(),["text"]="重启后也应保留的留言"});Check(offline.GetProperty("ok").GetBoolean(),"offline message acknowledged");

 string sellerId=a.Id,saveA=new string('1',32),saveB=new string('2',32),saveC=new string('3',32),marketId=Guid.NewGuid().ToString("N");
 string parcel="""{"label":"茶色镜 [3/8]","nodes":[{"identifier":"night_stud.gear.tintFilter","unitCount":1,"children":[],"slots":[],"tags":[{"key":"night_stud.gear.remaining.v1","number":3}],"shape":null,"modified":null}]}""";
 Check((await a.Do("marketOffer",new(){["saveId"]=saveA,["trade"]=marketId,["payload"]=parcel,["price"]=130})).GetProperty("ok").GetBoolean(),"actual TCP uploads a real device into market escrow");
 string originalPhone=a.Last("welcome").GetProperty("phone").GetString()!;
 await a.DisposeAsync();a=null;await c.DisposeAsync();c=null;await Stop();await Start();
 b=await Login("tcp_contact_b");a=await Login("tcp_contact_a");c=await Login("tcp_contact_c");await b.Wait(f=>f.GetProperty("type").GetString()=="contacts");Check(b.Last("contacts").GetProperty("unread").GetInt32()==2,"unread survives actual server process restart");
 await b.Do("contactHistory",new(){["target"]=a.Id});Check(b.Last("contactHistory").GetProperty("messages").GetArrayLength()==2,"both messages restored from actual database");
 long sequence=b.Last("contactHistory").GetProperty("messages")[1].GetProperty("sequence").GetInt64();await b.Do("contactRead",new(){["target"]=a.Id,["sequence"]=sequence});Check(b.Last("contacts").GetProperty("unread").GetInt32()==0,"real read receipt");

 Check(a.Last("welcome").GetProperty("phone").GetString()==originalPhone,"account number remains identical across actual process restart");
 await a.DisposeAsync();a=null;
 Check((await b.Do("marketBrowse",new(){["saveId"]=saveB,["direction"]="buy",["choice"]=0})).GetProperty("ok").GetBoolean(),"buyer browses while original seller is offline");
 Check(b.Last("market").GetProperty("items").EnumerateArray().Any(i=>i.GetProperty("id").GetString()==marketId),"seller's item survives a real server restart");
 Check((await b.Do("cashTransfer",new(){["saveId"]=saveB,["transfer"]=Guid.NewGuid().ToString("N"),["direction"]="in",["amount"]=500})).GetProperty("ok").GetBoolean(),"buyer funds the same production wallet used by card games");
 async Task<bool> Market(Peer who,string action,string save,Dictionary<string,object?> fields){
     fields["saveId"]=save;return (await who.Do(action,fields)).GetProperty("ok").GetBoolean();
 }
 bool ListingVisible(Peer who)=>who.Last("market").GetProperty("items").EnumerateArray().Any(i=>i.GetProperty("id").GetString()==marketId);
 Check(b.Last("welcome").GetProperty("features").EnumerateArray().Any(x=>x.GetString()=="marketSafety"),"server negotiates the market moderation feature");
 Check(await Market(b,"marketReport",saveB,new(){["trade"]=marketId,["text"]="spam",["target"]=c.Id})&&b.Last("marketSafety").GetProperty("recorded").GetBoolean(),"buyer reports a listing; server derives the seller");
 Check(await Market(b,"marketReport",saveB,new(){["trade"]=marketId,["text"]="misleading"})&&!b.Last("marketSafety").GetProperty("recorded").GetBoolean(),"a second report on the same listing is idempotent");
 Check(await Market(b,"marketBlock",saveB,new(){["target"]=sellerId,["blocked"]=true}),"buyer blocks an offline seller");
 Check(await Market(b,"marketBrowse",saveB,new(){["direction"]="buy"})&&!ListingVisible(b),"blocked listings disappear from browse");
 Check(await Market(c,"marketBrowse",saveC,new(){["direction"]="buy"})&&ListingVisible(c),"report and block do not alter another shopper's market");
 string alternateSave=new string('4',32);
 Check(!await Market(b,"marketPreview",alternateSave,new(){["trade"]=marketId})&&
    !await Market(b,"marketBuy",saveB,new(){["trade"]=marketId,["price"]=130}),"old detail and purchase paths respect the account-wide block");
 Check(await Market(b,"marketBrowse",saveB,new(){["direction"]="buy"})&&b.Last("market").GetProperty("available").GetInt32()==500,"blocked purchase leaves wallet intact");
 await b.DisposeAsync();b=null;await c.DisposeAsync();c=null;await Stop();await Start();
 b=await Login("tcp_contact_b");c=await Login("tcp_contact_c");
 Check(await Market(b,"marketBlocked",alternateSave,new())&&b.Last("marketBlocked").GetProperty("sellers").EnumerateArray().Any(s=>s.GetProperty("id").GetString()==sellerId),"account-wide block remains after server restart");
 Check(await Market(b,"marketReport",saveB,new(){["trade"]=marketId,["text"]="spam"})&&!b.Last("marketSafety").GetProperty("recorded").GetBoolean(),"reported listing remains recorded after restart");
 Check(await Market(b,"marketBlock",saveB,new(){["target"]=sellerId,["blocked"]=false})&&
    await Market(b,"marketPreview",saveB,new(){["trade"]=marketId}),"unblocking restores access to the listing");
 Check((await b.Do("marketBuy",new(){["saveId"]=saveB,["trade"]=marketId,["price"]=130})).GetProperty("ok").GetBoolean(),"offline seller's listing can be bought through production HTTP/WebSocket server");
 Check(b.Last("market").GetProperty("available").GetInt32()==370&&b.Last("market").GetProperty("receipt").GetProperty("payload").GetString()==parcel,"wire receipt contains exact device state and one debit");
 await b.Do("marketBuy",new(){["saveId"]=saveB,["trade"]=marketId,["price"]=130});Check(b.Last("market").GetProperty("available").GetInt32()==370,"actual network retry cannot pay twice");
 Check(!(await c.Do("marketStatus",new(){["saveId"]=saveC,["trade"]=marketId})).GetProperty("ok").GetBoolean(),"third socket cannot read private purchase payload");
 a=await Login("tcp_contact_a");await a.Do("cashWallet",new(){["saveId"]=saveA});Check(a.Last("cash").GetProperty("available").GetInt32()==130,"offline proceeds reach original seller save after reconnect");
 Check(await Market(b,"marketBlock",saveB,new(){["target"]=sellerId,["blocked"]=true})&&
    await Market(b,"marketBuy",saveB,new(){["trade"]=marketId,["price"]=130}),"later block preserves idempotent receipt for the previous purchase");
 await b.Do("marketDelivered",new(){["saveId"]=saveB,["trade"]=marketId});await b.Do("marketStatus",new(){["saveId"]=saveB,["trade"]=marketId});Check(b.Last("market").GetProperty("receipt").GetProperty("delivered").GetBoolean()&&b.Last("market").GetProperty("receipt").GetProperty("payload").GetString()=="","real acknowledgement clears only an already delivered item");
 var numbers=new[]{originalPhone,b.Last("welcome").GetProperty("phone").GetString(),c.Last("welcome").GetProperty("phone").GetString()};
 var unused=Enumerable.Range(999990,10).Select(n=>n.ToString()).First(n=>!numbers.Contains(n));
 Check(!(await a.Do("phoneDial",new(){["number"]=unused})).GetProperty("ok").GetBoolean()&&
    a.Count("phoneResolved")==0,"unknown six-digit number has no player identity");
 await a.Do("phoneDial",new(){["number"]=b.Last("welcome").GetProperty("phone").GetString()});await b.Wait(f=>f.GetProperty("type").GetString()=="phone");string call=b.Last("phone").GetProperty("id").GetString()!;Check(b.Last("phone").GetProperty("incoming").GetBoolean(),"real incoming call");
 var bad=await c.Do("phoneAccept",new(){["call"]=call});Check(!bad.GetProperty("ok").GetBoolean(),"real third party cannot accept");
 await b.Do("phoneAccept",new(){["call"]=call});Check(b.Last("phone").GetProperty("state").GetString()=="connected","real call accepted");
 await a.Do("contactSend",new(){["target"]=b.Id,["call"]=call,["text"]="接通后的文字"});await b.Wait(f=>f.GetProperty("type").GetString()=="contactMessage");Check(c.Count("contactMessage")==0&&c.Count("phone")==0,"real call remains private");
 string receipt=a.Last("contactMessage").GetProperty("message").GetProperty("id").GetString()!;int priorMessages=a.Count("contactMessage");await a.Do("contactReceipt",new(){["receipt"]=receipt});Check(a.Count("contactMessage")==priorMessages+1,"sender can recover the saved message receipt");
 await c.Do("contactReceipt",new(){["receipt"]=receipt});Check(c.Count("contactMessage")==0,"third party cannot recover sender receipt");
 await b.Do("contactSettings",new(){["allowCalls"]=false,["allowMessages"]=false});Check(b.Last("phone").GetProperty("state").GetString()=="ended","do not disturb hangs up active call");
 int resolved=a.Count("phoneResolved");
 Check(!(await a.Do("phoneDial",new(){["number"]=numbers[1]})).GetProperty("ok").GetBoolean()&&
    a.Count("phoneResolved")==resolved+1,"known player number is still resolved when redial is throttled or recipient declines calls");
 Check(!(await a.Do("contactSend",new(){["target"]=b.Id,["text"]="不该收到"})).GetProperty("ok").GetBoolean(),"private message opt-out enforced on TCP");
 foreach(string key in new[]{"target","call","receipt","text"}){var payload=new Dictionary<string,object?>{["target"]=b.Id,["text"]="null probe",[key]=null};Check(!(await a.Do("contactSend",payload)).GetProperty("ok").GetBoolean(),"malformed null field rejected: "+key);}
 Check((await http.GetAsync("health")).IsSuccessStatusCode,"server remains healthy after hostile payloads");
 await b.Do("contactSettings",new(){["allowCalls"]=true,["allowMessages"]=true});
 await b.Do("phoneStart",new(){["target"]=c.Id});await c.Wait(f=>f.GetProperty("type").GetString()=="phone");string secondCall=b.Last("phone").GetProperty("id").GetString()!;await c.DisposeAsync();c=null;await b.Wait(f=>f.GetProperty("type").GetString()=="phone"&&f.GetProperty("state").GetString()=="ended"&&f.GetProperty("id").GetString()==secondCall);Check(b.Last("phone").GetProperty("reason").GetString()=="disconnected","actual socket disconnect ends ringing call");
 // A borrows from B against an existing listing. Dedicated test accounts and loopback server.
 async Task<bool> LoanCommand(Peer peer,string op,string save,string id="",int revision=0,int amount=0){
     var reply=await peer.Do(op,new(){["saveId"]=save,["trade"]=id,["revision"]=revision,["amount"]=amount});
     return reply.GetProperty("ok").GetBoolean();
 }
 async Task<int> Balance(Peer user,string save){
     await user.Do("cashWallet",new(){["saveId"]=save});return user.Last("cash").GetProperty("available").GetInt32();
 }
 async Task<(string note,string lot)> OfferLoan(string connection,int principal,int total,long due){
     var lot=Guid.NewGuid().ToString("N");var note=Guid.NewGuid().ToString("N");
     await a!.Do("marketOffer",new(){["saveId"]=saveA,["trade"]=lot,["payload"]=parcel,["price"]=900});
     var offer=new Dictionary<string,object?>{["saveId"]=saveA,["trade"]=note,["target"]=b!.Id,["call"]=connection,["item"]=lot,["amount"]=principal,["price"]=total,["sequence"]=due};
     Check((await a.Do("peerOffer",offer)).GetProperty("ok").GetBoolean(),"borrower offers specific server-held item");
     Check((await a.Do("peerOffer",offer)).GetProperty("ok").GetBoolean(),"retry same offer preserves one collateral lock");
     Check(!(await c!.Do("marketBuy",new(){["saveId"]=saveC,["trade"]=lot,["price"]=900})).GetProperty("ok").GetBoolean(),"pledged item cannot be bought");
     return (note,lot);
 }
 await a.DisposeAsync();await b.DisposeAsync();a=b=null;await Stop();await Start();
 a=await Login("tcp_contact_a");b=await Login("tcp_contact_b");c=await Login("tcp_contact_c");
 var startCall=await a.Do("phoneStart",new(){["target"]=b.Id});Check(startCall.GetProperty("ok").GetBoolean(),"phone ready for loan");
 var loanCall=a.Last("phone").GetProperty("id").GetString()!;
 await b.Do("phoneAccept",new(){["call"]=loanCall});
 await b.Do("cashTransfer",new(){["saveId"]=saveB,["transfer"]=Guid.NewGuid().ToString("N"),["direction"]="in",["amount"]=50000});
 await Task.Delay(1050);
 long deadline=DateTimeOffset.UtcNow.ToUnixTimeSeconds()+65;
 var late=await OfferLoan(loanCall,20000,22000,deadline);
 var normal=await OfferLoan(loanCall,15000,16000,deadline+86400);
 var declined=await OfferLoan(loanCall,17500,18000,deadline+86400);
 Check(await LoanCommand(b,"peerCancel",saveB,declined.note,1),"decline unlocks unsigned collateral");
 Check(!await LoanCommand(b,"peerSign",saveB,declined.note,1),"withdrawn terms cannot be signed");
 Check((await b.Do("peerInspect",new(){["saveId"]=saveB,["trade"]=normal.note})).GetProperty("ok").GetBoolean()&&b.Last("peerParcel").GetProperty("payload").GetString()==parcel,"named lender can inspect the actual pledged parcel before signing");
 Check(!(await c.Do("peerInspect",new(){["saveId"]=saveC,["trade"]=normal.note})).GetProperty("ok").GetBoolean(),"third account cannot inspect a pledge");
 await Task.Delay(1050);
 Check(await LoanCommand(c,"peerNotes",saveC)&&c.Last("peerNotes").GetProperty("notes").GetArrayLength()==0,"third party cannot see notes");
 Check(!await LoanCommand(c,"peerSign",saveC,normal.note,1),"third party cannot sign");
 Check(await LoanCommand(b,"peerSign",saveB,normal.note,1)&&await LoanCommand(b,"peerSign",saveB,late.note,1),"lender signs and funds two contracts");
 Check(!await LoanCommand(b,"peerSign",saveB,normal.note,1),"repeated signing cannot disburse twice");
 Check(!await LoanCommand(a,"peerPay",saveC,normal.note,2,100),"wrong save cannot repay");
 Check(!await LoanCommand(a,"peerPay",saveA,normal.note,2,16001),"overpayment refused");
 Check(await LoanCommand(a,"peerPay",saveA,late.note,2,19500),"partial 19500 held for redemption");
 Check(!await LoanCommand(a,"peerPay",saveA,late.note,2,19500),"retry stale revision cannot deduct twice");
 await a.DisposeAsync();await b.DisposeAsync();await c.DisposeAsync();a=b=c=null;await Stop();await Start();
 b=await Login("tcp_contact_b");a=await Login("tcp_contact_a");
 Check(await LoanCommand(a,"peerNotes",saveA)&&a.Last("peerNotes").GetProperty("notes").EnumerateArray().Any(r=>r.GetProperty("id").GetString()==late.note&&r.GetProperty("paid").GetInt32()==19500),"restart retains escrow and exact original save");
 await a.Do("cashTransfer",new(){["saveId"]=saveA,["transfer"]=Guid.NewGuid().ToString("N"),["direction"]="in",["amount"]=2000});
 await b.DisposeAsync();b=null;
 Check(await LoanCommand(a,"peerPay",saveA,normal.note,2,16000),"fully repay with lender offline");
 b=await Login("tcp_contact_b");
 Check(await LoanCommand(b,"peerCollect",saveB,normal.note,3)&&!await LoanCommand(b,"peerCollect",saveB,normal.note,3),"offline lender claims exact repayment once");
 Check((await a.Do("marketStatus",new(){["saveId"]=saveA,["trade"]=normal.lot})).GetProperty("ok").GetBoolean()&&a.Last("market").GetProperty("receipt").GetProperty("state").GetString()=="cancelled","paid loan releases original item for borrower pickup");
 await a.Do("marketDelivered",new(){["saveId"]=saveA,["trade"]=normal.lot});
 await a.DisposeAsync();await b.DisposeAsync();a=b=null;
 await Task.Delay(TimeSpan.FromSeconds(Math.Max(0,deadline-DateTimeOffset.UtcNow.ToUnixTimeSeconds()+1)));
 a=await Login("tcp_contact_a");b=await Login("tcp_contact_b");
 Check(!await LoanCommand(a,"peerPay",saveA,late.note,3,2500),"late repayment rejected at server deadline");
 Check(await LoanCommand(a,"peerCollect",saveA,late.note,4),"borrower reclaims partial payment on default");
 Check(!await LoanCommand(b,"peerCollect",saveB,late.note,4),"lender cannot collect both partial cash and whole item");
 await b.Do("marketStatus",new(){["saveId"]=saveB,["trade"]=late.lot});
 var forfeited=b.Last("market").GetProperty("receipt");
 Check(forfeited.GetProperty("state").GetString()=="foreclosed"&&forfeited.GetProperty("payload").GetString()==parcel,"default transfers exact original device and remaining durability");
 Check((await b.Do("marketDelivered",new(){["saveId"]=saveB,["trade"]=late.lot})).GetProperty("ok").GetBoolean(),"lender acknowledges original parcel");
 Check(await Balance(a,saveA)==21130&&await Balance(b,saveB)==31370,"both wallets reconcile across full repayment, refund and forfeiture");

 string borrowerSave=new string('4',32),lenderSave=new string('5',32),friendId=Guid.NewGuid().ToString("N");
 string lenderPhone=b.Last("welcome").GetProperty("phone").GetString()!;
 string lenderId=b.Id;
 async Task<bool> PhoneCredit(Peer actor,string action,string save,string other,string callId="",int revision=0,int amount=0,long due=0,int total=0){
     return (await actor.Do(action,new(){["saveId"]=save,["target"]=other,["trade"]=friendId,["call"]=callId,
         ["revision"]=revision,["amount"]=amount,["sequence"]=due,["price"]=total})).GetProperty("ok").GetBoolean();
 }
 long friendDue=DateTimeOffset.UtcNow.ToUnixTimeSeconds()+86400;
 Check(!await PhoneCredit(a,"friendAsk",borrowerSave,lenderId,amount:12000,due:friendDue),"phone loan request requires a connected call");
 await a.Do("phoneDial",new(){["number"]=lenderPhone});
 string friendCall=a.Last("phone").GetProperty("id").GetString()!;
 await b.Do("phoneAccept",new(){["call"]=friendCall});
 Check(await PhoneCredit(a,"friendAsk",borrowerSave,lenderId,friendCall,amount:12000,due:friendDue),"connected caller can request the exact principal and deadline");
 await a.Do("friendNotes",new(){["saveId"]=borrowerSave,["number"]="999999"});
 Check(a.Last("friendNotes").GetProperty("notes").GetArrayLength()==0,"unknown number does not expose the caller's other loan notes");
 await b.Do("friendNotes",new(){["saveId"]=lenderSave,["target"]=a.Id});
 var offered=b.Last("friendNotes").GetProperty("notes")[0];
 Check(offered.GetProperty("state").GetString()=="asking"&&offered.GetProperty("due").GetInt64()==friendDue,"recipient can read the outstanding request before funding");
 Check(!await PhoneCredit(b,"friendAgree",lenderSave,a.Id,friendCall,1),"unfunded lender cannot create a payout");
 await b.Do("cashTransfer",new(){["saveId"]=lenderSave,["transfer"]=Guid.NewGuid().ToString("N"),["direction"]="in",["amount"]=16000});
 Check(await PhoneCredit(b,"friendAgree",lenderSave,a.Id,friendCall,1)&&await Balance(b,lenderSave)==4000,"consent debits the lender exactly once");
 Check(!await PhoneCredit(b,"friendAgree",lenderSave,a.Id,friendCall,1)&&await Balance(b,lenderSave)==4000,"a repeated acceptance is harmless");
 await a.Do("friendPayouts",new(){["saveId"]=borrowerSave});
 var payoutReceipt=a.Last("friendPayout").GetProperty("receipt");
 string transfer=payoutReceipt.GetProperty("id").GetString()!;
 Check(payoutReceipt.GetProperty("amount").GetInt32()==12000&&payoutReceipt.GetProperty("state").GetString()=="reserved","borrower has an exact shop-funds delivery receipt");
 await a.Do("cashDelivered",new(){["saveId"]=borrowerSave,["transfer"]=transfer});
 int pastPayouts=a.Count("friendPayout");
 await a.Do("friendPayouts",new(){["saveId"]=borrowerSave});
 Check(a.Count("friendPayout")==pastPayouts,"acknowledged payout cannot be delivered again");
 await b.DisposeAsync();b=null;
 await a.Do("cashTransfer",new(){["saveId"]=borrowerSave,["transfer"]=Guid.NewGuid().ToString("N"),["direction"]="in",["amount"]=12000});
 Check(await PhoneCredit(a,"friendRepay",borrowerSave,lenderId,revision:2,amount:3500),"borrower can make a partial payment while lender is offline");
 Check(!await PhoneCredit(a,"friendRepay",borrowerSave,lenderId,revision:2,amount:3500)&&await Balance(a,borrowerSave)==8500,"a repeated payment cannot charge the borrower again");
 Check(await PhoneCredit(a,"friendRepay",borrowerSave,lenderId,revision:3,amount:8500)&&await Balance(a,borrowerSave)==0,"remaining payment closes the note");
 await a.Do("friendNotes",new(){["saveId"]=borrowerSave,["number"]=lenderPhone});
 Check(a.Last("friendNotes").GetProperty("notes")[0].GetProperty("state").GetString()=="paid","offline phone number still resolves the settled agreement");
 b=await Login("tcp_contact_b");
 Check(await Balance(b,lenderSave)==16000,"offline payments go to the original lender wallet");

 friendId=Guid.NewGuid().ToString("N");
 Check((await b.Do("phoneDial",new(){["number"]=a.Last("welcome").GetProperty("phone").GetString()})).GetProperty("ok").GetBoolean(),"the lender can initiate the loan call");
 friendCall=b.Last("phone").GetProperty("id").GetString()!;
 Check((await a.Do("phoneAccept",new(){["call"]=friendCall})).GetProperty("ok").GetBoolean(),"borrower answers the lender's call");
 Check(await PhoneCredit(a,"friendAsk",borrowerSave,lenderId,friendCall,amount:9000,due:friendDue,total:20000),"borrower requests the principal and a repayment date");
 await a.Do("friendNotes",new(){["saveId"]=borrowerSave,["number"]=lenderPhone});
 var request=a.Last("friendNotes").GetProperty("notes")[0];
 Check(request.GetProperty("interest").GetInt32()==0&&request.GetProperty("total").GetInt32()==9000,"borrower input cannot set interest on the request");
 Check(await PhoneCredit(b,"friendQuote",lenderSave,a.Id,friendCall,1,total:10200),"only the lender issues the interest quote");
 Check(await Balance(b,lenderSave)==16000,"the lender wallet is not debited by the quote alone");
 await a.DisposeAsync();await b.DisposeAsync();a=b=null;await Stop();await Start();
 a=await Login("tcp_contact_a");b=await Login("tcp_contact_b");
 Check(!await PhoneCredit(a,"friendAccept",borrowerSave,lenderId,revision:2,total:9000),"acceptance must match the disclosed repayment total");
 Check(await PhoneCredit(a,"friendAccept",borrowerSave,lenderId,revision:2,total:10200)&&await Balance(b,lenderSave)==7000,"confirmed quote funds principal once");
 Check(!await PhoneCredit(a,"friendAccept",borrowerSave,lenderId,revision:2,total:10200)&&await Balance(b,lenderSave)==7000,"confirmed quote cannot be replayed");
 await a.Do("friendPayouts",new(){["saveId"]=borrowerSave});
 payoutReceipt=a.Last("friendPayout").GetProperty("receipt");
 Check(payoutReceipt.GetProperty("amount").GetInt32()==9000,"the accepted quote delivers principal only");
 await a.Do("cashDelivered",new(){["saveId"]=borrowerSave,["transfer"]=payoutReceipt.GetProperty("id").GetString()});
 await b.DisposeAsync();b=null;
 await a.Do("cashTransfer",new(){["saveId"]=borrowerSave,["transfer"]=Guid.NewGuid().ToString("N"),["direction"]="in",["amount"]=10200});
 Check(await PhoneCredit(a,"friendRepay",borrowerSave,lenderId,revision:3,amount:9000),"borrower can pay the principal portion first");
 await a.Do("friendNotes",new(){["saveId"]=borrowerSave,["number"]=lenderPhone});
 Check(a.Last("friendNotes").GetProperty("notes")[0].GetProperty("state").GetString()=="open","agreed interest remains owed after principal-size payment");
 Check(await PhoneCredit(a,"friendRepay",borrowerSave,lenderId,revision:4,amount:1200),"paying the agreed interest closes the note");
 b=await Login("tcp_contact_b");
 Check(await Balance(b,lenderSave)==17200,"the correct interest reaches the offline lender wallet");

 File.WriteAllText(Path.Combine(directory,"success.txt"),$"PASS {checks} real HTTP/WebSocket assertions across server restarts, including market reports and blocks, player dialing, secured loans, lender quotes and offline repayment.");Console.WriteLine(File.ReadAllText(Path.Combine(directory,"success.txt")));
}finally{if(a!=null)await a.DisposeAsync();if(b!=null)await b.DisposeAsync();if(c!=null)await c.DisposeAsync();await Stop();File.WriteAllLines(Path.Combine(directory,"server-console.log"),log);}

sealed class Peer:IAsyncDisposable {
 readonly ClientWebSocket socket=new();readonly CancellationTokenSource stop=new();Task pump=Task.CompletedTask;readonly ConcurrentQueue<JsonElement> frames=new();public string Id="";
 public static async Task<Peer> Connect(string address,string token,string id){var p=new Peer{Id=id};await p.socket.ConnectAsync(new Uri(address.Replace("http:","ws:")+"/ws"),p.stop.Token);p.pump=p.Pump();await p.Send(new{type="hello",protocol=1,token,capabilities=new[]{"contacts","storeStakes"},games=new[]{"stud","landlord","mahjong"}});await p.Wait(f=>f.GetProperty("type").GetString()=="welcome");return p;}
 async Task Pump(){try{var buffer=new byte[4096];while(!stop.IsCancellationRequested){using var body=new MemoryStream();WebSocketReceiveResult frame;do{frame=await socket.ReceiveAsync(buffer,stop.Token);if(frame.MessageType==WebSocketMessageType.Close)return;body.Write(buffer,0,frame.Count);if(body.Length>131072)throw new Exception("oversize frame");}while(!frame.EndOfMessage);using var json=JsonDocument.Parse(body.ToArray());frames.Enqueue(json.RootElement.Clone());}}catch(Exception e)when(e is OperationCanceledException or WebSocketException or ObjectDisposedException){}}
 Task Send(object value)=>socket.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value)),WebSocketMessageType.Text,true,stop.Token);
 public JsonElement Last(string type)=>frames.LastOrDefault(f=>f.GetProperty("type").GetString()==type);
 public int Count(string type)=>frames.Count(f=>f.GetProperty("type").GetString()==type);
 public async Task<JsonElement> Wait(Func<JsonElement,bool> predicate){for(int n=0;n<500;n++){var frame=frames.LastOrDefault(predicate);if(frame.ValueKind==JsonValueKind.Object)return frame;await Task.Delay(10);}throw new Exception("wire reply timeout");}
 public async Task<JsonElement> Do(string type,Dictionary<string,object?>? payload=null){payload??=new();string id=Guid.NewGuid().ToString("N");payload["type"]=type;payload["id"]=id;await Send(payload);var ack=await Wait(f=>f.GetProperty("type").GetString()=="ack"&&f.GetProperty("id").GetString()==id);await Task.Delay(15);return ack;}
 public async ValueTask DisposeAsync(){if(stop.IsCancellationRequested)return;socket.Abort();stop.Cancel();await pump;socket.Dispose();stop.Dispose();}
}
