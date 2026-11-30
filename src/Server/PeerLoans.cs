namespace NightStud.Server;

public sealed partial class RoomHub {
    readonly PeerLoanLedger? peerLoans=accounts==null?null:new(accounts);
    DateTime nextLoanExpiry=DateTime.MinValue;
    void TickPeerLoans(DateTime now){
        if(peerLoans==null||now<nextLoanExpiry)return;
        nextLoanExpiry=now.AddMinutes(1);peerLoans.Expire();
    }
    void PeerLoanCommand(Session session,Command command){
        Need(session.AccountId!=null&&session.StoreStakes&&peerLoans!=null&&cash!=null,"account_required","请先登录联机账号。");
        if(command.Type=="peerInspect"){
            session.Client!.Send(new{type="peerParcel",saveId=command.SaveId,trade=command.Trade,payload=peerLoans.Inspect(session.Id,command.SaveId,command.Trade)});return;
        }
        if(command.Type=="peerNotes"){
            int page=command.Choice??0;var notes=peerLoans.Page(session.Id,command.SaveId,page);
            session.Client!.Send(new{type="peerNotes",saveId=command.SaveId,page,more=notes.Length>4,available=cash.Balance(session.Id,command.SaveId),
                notes=notes.Take(4).Select(n=>new{n.Id,n.Label,n.Principal,n.Total,n.Paid,n.Due,n.Revision,n.State,n.Collectible,
                    borrower=n.Borrower==session.Id,peer=contacts?.Identity(n.Borrower==session.Id?n.Lender:n.Borrower)?.Name??"玩家"})});
            return;
        }
        FundsRate(session);
        if(command.Type=="peerOffer"){
            Need(command.Call!=null&&phoneCalls.TryGetValue(command.Call,out var connected)&&connected.State=="connected"&&connected.Expires>DateTime.UtcNow
                &&(connected.To==session.Id&&connected.From==command.Target||connected.From==session.Id&&connected.To==command.Target),"call_unavailable","请先接通对方的玩家电话。");
            ContactPeer(session,command.Target);
            peerLoans.Offer(session.Id,command.SaveId,command.Target,command.Trade,command.Item,command.Amount??0,command.Price,command.Sequence);
            FindPlayer(command.Target)?.Client?.Send(new{type="peerNotice",name=session.Name});
        }else{
            var before=peerLoans.Act(session.Id,command.SaveId,command.Trade,command.Revision??-1,command.Type,command.Amount??0);
            bool borrower=before.Borrower==session.Id;
            FindPlayer(borrower?before.Lender:before.Borrower)?.Client?.Send(new{type="peerChanged",saveId=borrower?before.LenderSave:before.BorrowerSave});
        }
    }
}
