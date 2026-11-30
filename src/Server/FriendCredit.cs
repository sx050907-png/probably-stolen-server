using Microsoft.Data.Sqlite;

namespace NightStud.Server;

public sealed partial class RoomHub {
    readonly FriendCredit? friendCredit=accounts==null?null:new FriendCredit(accounts);
    void FriendCreditCommand(Session s,Command c){
        Need(s.AccountId!=null&&s.StoreStakes&&friendCredit!=null&&cash!=null,"account_required","请先登录联机账号。");
        Need(Guid.TryParseExact(c.SaveId,"N",out _),"save_id","没有找到经营存档。");
        if(c.Type=="friendPayouts"){
            foreach(var pay in friendCredit.Pending(s.Id,c.SaveId))
                s.Client!.Send(new{type="friendPayout",saveId=c.SaveId,receipt=pay.Receipt,available=cash.Balance(s.Id,c.SaveId),
                    loan=new{id=pay.NoteId,principal=pay.Receipt.Amount,pay.Interest,pay.Due,lender=contacts?.Identity(pay.Lender)?.Name??"玩家"}});
            return;
        }
        string peer=c.Target??"";
        if(c.Type=="friendNotes"){
            if(peer.Length==0&&c.Number is {Length:6})peer=phones?.Resolve(c.Number)?.Id??"";
            var notes=peer.Length==0?Array.Empty<FriendCredit.Note>():friendCredit.Notes(s.Id,c.SaveId,peer,c.Choice??0);
            s.Client!.Send(new{type="friendNotes",saveId=c.SaveId,peer,number=c.Number,page=c.Choice??0,more=notes.Length>4,
                notes=notes.Take(4).Select(n=>new{n.Id,n.Amount,n.Interest,n.Total,n.Paid,n.Due,n.State,n.Revision,borrower=n.Borrower==s.Id,
                  peer=n.Borrower==s.Id?n.Lender:n.Borrower,name=contacts?.Identity(n.Borrower==s.Id?n.Lender:n.Borrower)?.Name??""})});return;
        }
        if(c.Type=="friendAsk"||c.Type=="friendAgree"||c.Type=="friendQuote"){
            Need(c.Call!=null&&phoneCalls.TryGetValue(c.Call,out var call)&&call.State=="connected"&&call.Expires>DateTime.UtcNow&&
                (call.From==s.Id&&call.To==peer||call.To==s.Id&&call.From==peer),"no_call","请先接通对方的电话。");
            ContactPeer(s,peer);
        }
        var note=c.Type=="friendAsk"?friendCredit.Ask(s.Id,c.SaveId,peer,c.Trade,c.Amount??0,c.Sequence):
            friendCredit.Act(s.Id,c.SaveId,peer,c.Trade,c.Revision??-1,c.Type,c.Amount??0,c.Price);
        foreach(var party in new[]{note.Borrower,note.Lender})
            FindPlayer(party)?.Client?.Send(new{type="friendChanged",peer=party==note.Borrower?note.Lender:note.Borrower,saveId=party==note.Borrower?note.Save:note.FundingSave,action=c.Type});
    }
}

public sealed class FriendCredit {
    readonly Accounts accounts;
    public record Note(string Id,string Borrower,string Save,string Lender,string FundingSave,int Amount,int Interest,int Paid,long Due,string State,int Revision){
        public int Total=>Amount+Interest;
    }
    public record Payout(StakeLedger.Receipt Receipt,string NoteId,string Lender,int Interest,long Due);
    const string Columns="id,borrower,save,lender,funding_save,amount,interest,paid,due,state,rev";
    public FriendCredit(Accounts accounts){
        this.accounts=accounts;using var db=accounts.Open();using var tx=db.BeginTransaction();
        using var cmd=Sql(db,tx,"""
            CREATE TABLE IF NOT EXISTS friend_credit(id TEXT PRIMARY KEY,borrower TEXT NOT NULL,save TEXT NOT NULL,lender TEXT NOT NULL,funding_save TEXT NOT NULL DEFAULT '',
              amount INTEGER NOT NULL,interest INTEGER NOT NULL DEFAULT 0,paid INTEGER NOT NULL DEFAULT 0,due INTEGER NOT NULL,state TEXT NOT NULL,rev INTEGER NOT NULL DEFAULT 1,payout TEXT UNIQUE);
            CREATE UNIQUE INDEX IF NOT EXISTS friend_active ON friend_credit(borrower,save,lender) WHERE state IN ('asking','quoted','open');
            DROP INDEX IF EXISTS friend_open;
            CREATE INDEX IF NOT EXISTS friend_lender ON friend_credit(lender,state);
            """);
        cmd.ExecuteNonQuery();
        bool hasInterest=false;
        using(var schema=Sql(db,tx,"PRAGMA table_info(friend_credit)"))
        using(var fields=schema.ExecuteReader())
            while(fields.Read())if(fields.GetString(1)=="interest")hasInterest=true;
        if(!hasInterest){
            using var migration=Sql(db,tx,"ALTER TABLE friend_credit ADD COLUMN interest INTEGER NOT NULL DEFAULT 0");
            migration.ExecuteNonQuery();
        }
        tx.Commit();
    }
    static SqliteCommand Sql(SqliteConnection db,SqliteTransaction? tx,string sql,params (string,object)[] args){
        var c=db.CreateCommand();c.Transaction=tx;c.CommandText=sql;foreach(var (name,value) in args)c.Parameters.AddWithValue(name,value);return c;
    }
    static void Check(bool ok,string message){if(!ok)throw new WireFault("friend_credit",message);}
    static Note Read(SqliteDataReader r)=>new(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetString(4),r.GetInt32(5),r.GetInt32(6),r.GetInt32(7),r.GetInt64(8),r.GetString(9),r.GetInt32(10));
    static Note? Find(SqliteConnection db,SqliteTransaction tx,string id){
        using var c=Sql(db,tx,"SELECT "+Columns+" FROM friend_credit WHERE id=$id",("$id",id));using var r=c.ExecuteReader();return r.Read()?Read(r):null;
    }
    static void Expire(SqliteConnection db,SqliteTransaction tx){
        using var c=Sql(db,tx,"UPDATE friend_credit SET state='expired',rev=rev+1 WHERE state IN ('asking','quoted') AND due<=$now",("$now",DateTimeOffset.UtcNow.ToUnixTimeSeconds()));c.ExecuteNonQuery();
    }
    public Note Ask(string borrower,string save,string lender,string id,int amount,long due){
        Check(Guid.TryParseExact(id,"N",out _)&&borrower!=lender&&amount is >0 and <=StakeLedger.MaxTransfer,"请核对借款金额。");
        using var db=accounts.Open();using var tx=db.BeginTransaction();Expire(db,tx);
        var old=Find(db,tx,id);if(old!=null){Check(old.Borrower==borrower&&old.Save==save&&old.Lender==lender&&old.Amount==amount&&old.Due==due,"借条内容已变。");return old;}
        long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();Check(due>now&&due<=now+30*86400,"还款时间须在未来三十天内。");
        using var insert=Sql(db,tx,"INSERT OR IGNORE INTO friend_credit(id,borrower,save,lender,amount,due,state) VALUES($id,$b,$s,$l,$a,$d,'asking')",("$id",id),("$b",borrower),("$s",save),("$l",lender),("$a",amount),("$d",due));
        Check(insert.ExecuteNonQuery()==1,"先处理你和这位朋友之间的上一张借条。");var note=Find(db,tx,id)!;tx.Commit();return note;
    }
    public Note Act(string who,string save,string peer,string id,long revision,string op,int amount,int reviewedTotal=0){
        using var db=accounts.Open();using var tx=db.BeginTransaction();Expire(db,tx);
        var n=Find(db,tx,id)??throw new WireFault("friend_credit","没有这张借条。");
        bool owes=n.Borrower==who&&n.Save==save&&peer==n.Lender;
        bool lends=n.Lender==who&&peer==n.Borrower&&(n.FundingSave==save||n.State=="asking");
        Check((owes||lends)&&n.Revision==revision,"借条已变，或不属于当前存档。");
        if(op=="friendQuote"){
            Check(lends&&n.State=="asking","请由出借人填写利息。");
            Check(reviewedTotal>n.Amount&&reviewedTotal<=StakeLedger.MaxTransfer,"本金和利息合计不得超过 100 万信用点。");
            using var quote=Sql(db,tx,"UPDATE friend_credit SET funding_save=$s,interest=$a,state='quoted',rev=rev+1 WHERE id=$i",
                ("$s",save),("$a",reviewedTotal-n.Amount),("$i",id));
            quote.ExecuteNonQuery();
        }else if(op=="friendAgree"||op=="friendAccept"){
            bool direct=op=="friendAgree";
            Check(direct?lends&&n.State=="asking":owes&&n.State=="quoted","这张借条不能再放款。");
            Check(direct?(reviewedTotal==0||reviewedTotal==n.Amount):reviewedTotal==n.Total,"请重新核对借条上的本息合计。");
            string fundingSave=direct?save:n.FundingSave;
            try{StakeLedger.Change(db,tx,n.Lender,fundingSave,-n.Amount);}
            catch(WireFault fault) when(!direct&&fault.Code=="cash_balance"){
                throw new WireFault("friend_credit","出借人的联机余额不足。请对方补足后再确认。");
            }
            string transfer=Guid.NewGuid().ToString("N");
            using var cash=Sql(db,tx,"INSERT INTO cash_transfers(id,account,save_id,direction,amount,state,created) VALUES($i,$b,$s,'out',$a,'reserved',$t)",("$i",transfer),("$b",n.Borrower),("$s",n.Save),("$a",n.Amount),("$t",DateTimeOffset.UtcNow.ToString("O")));cash.ExecuteNonQuery();
            using var sign=Sql(db,tx,"UPDATE friend_credit SET funding_save=$s,state='open',rev=rev+1,payout=$p WHERE id=$i",("$s",fundingSave),("$p",transfer),("$i",id));sign.ExecuteNonQuery();
        }else if(op=="friendDecline"){
            Check(n.State is "asking" or "quoted","借条已经签过。");using var c=Sql(db,tx,"UPDATE friend_credit SET state='cancelled',rev=rev+1 WHERE id=$i",("$i",id));c.ExecuteNonQuery();
        }else if(op=="friendRepay"){
            Check(owes&&n.State=="open"&&amount>0&&amount<=n.Total-n.Paid,"请核对还款金额。");
            StakeLedger.Change(db,tx,who,save,-amount);StakeLedger.Change(db,tx,n.Lender,n.FundingSave,amount);
            using var c=Sql(db,tx,"UPDATE friend_credit SET paid=paid+$a,state=CASE WHEN paid+$a=amount+interest THEN 'paid' ELSE 'open' END,rev=rev+1 WHERE id=$i",("$a",amount),("$i",id));c.ExecuteNonQuery();
        }else throw new WireFault("friend_credit","未知借条操作。");
        var result=Find(db,tx,id)!;tx.Commit();return result;
    }
    public Note[] Notes(string who,string save,string peer,int page){
        Check(page>=0&&page<=100000,"页码无效。");using var db=accounts.Open();using var tx=db.BeginTransaction();Expire(db,tx);
        using var q=Sql(db,tx,"SELECT "+Columns+" FROM friend_credit WHERE ((borrower=$w AND save=$s AND ($p='' OR lender=$p)) OR (lender=$w AND (funding_save=$s OR state='asking') AND ($p='' OR borrower=$p))) ORDER BY CASE state WHEN 'asking' THEN 0 WHEN 'quoted' THEN 0 WHEN 'open' THEN 1 ELSE 2 END,due DESC,id LIMIT 5 OFFSET $off",("$w",who),("$s",save),("$p",peer),("$off",page*4));
        var rows=new List<Note>();using(var r=q.ExecuteReader())while(r.Read())rows.Add(Read(r));tx.Commit();return rows.ToArray();
    }
    public Payout[] Pending(string who,string save){
        using var db=accounts.Open();using var q=Sql(db,null,"SELECT c.id,c.amount,f.id,f.lender,f.interest,f.due FROM friend_credit f JOIN cash_transfers c ON f.payout=c.id WHERE f.borrower=$w AND f.save=$s AND c.state='reserved' LIMIT 10",("$w",who),("$s",save));
        using var r=q.ExecuteReader();var rows=new List<Payout>();
        while(r.Read())rows.Add(new(new(r.GetString(0),"out","reserved",r.GetInt32(1)),r.GetString(2),r.GetString(3),r.GetInt32(4),r.GetInt64(5)));
        return rows.ToArray();
    }
}
