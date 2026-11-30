using Microsoft.Data.Sqlite;

namespace NightStud.Server;

// All writes involving a note, its collateral and either wallet share one transaction.
public sealed class PeerLoanLedger {
    readonly Accounts accounts;
    readonly Func<long> clock;
    public sealed record Note(string Id,string Borrower,string BorrowerSave,string Lender,string LenderSave,string Lot,string Label,int Principal,int Total,long Due,int Paid,string State,int Revision,int Collectible);
    const string Columns="id,borrower,borrower_save,lender,lender_save,lot,label,principal,total,due,paid,state,revision,collectible";
    public PeerLoanLedger(Accounts accounts,Func<long>? clock=null){
        this.accounts=accounts;this.clock=clock??(()=>DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        using var db=accounts.Open();using var c=Query(db,null,"""
            CREATE TABLE IF NOT EXISTS peer_loans(
              id TEXT PRIMARY KEY, borrower TEXT NOT NULL, borrower_save TEXT NOT NULL,
              lender TEXT NOT NULL, lender_save TEXT NOT NULL DEFAULT '', lot TEXT NOT NULL,label TEXT NOT NULL,
              principal INTEGER NOT NULL,total INTEGER NOT NULL,due INTEGER NOT NULL,paid INTEGER NOT NULL DEFAULT 0,
              state TEXT NOT NULL, revision INTEGER NOT NULL DEFAULT 1,collectible INTEGER NOT NULL DEFAULT 0);
            CREATE INDEX IF NOT EXISTS loan_borrower ON peer_loans(borrower,borrower_save);
            CREATE INDEX IF NOT EXISTS loan_lender ON peer_loans(lender,lender_save);
            CREATE INDEX IF NOT EXISTS loan_due ON peer_loans(state,due);
            """);c.ExecuteNonQuery();
    }
    static SqliteCommand Query(SqliteConnection db,SqliteTransaction? tx,string sql,params (string,object)[] args){
        var c=db.CreateCommand();c.Transaction=tx;c.CommandText=sql;
        foreach(var (key,value) in args)c.Parameters.AddWithValue(key,value);
        return c;
    }
    static void Require(bool ok,string message){if(!ok)throw new WireFault("peer_loan",message);}
    static void Key(string value)=>Require(value!=null&&value.Length==32&&value.All(c=>c is >= 'a' and <= 'f' or >= '0' and <= '9'),"借条、存档或货单编号无效。");
    static Note Read(SqliteDataReader r)=>new(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetString(4),r.GetString(5),r.GetString(6),r.GetInt32(7),r.GetInt32(8),r.GetInt64(9),r.GetInt32(10),r.GetString(11),r.GetInt32(12),r.GetInt32(13));
    static Note? Find(SqliteConnection db,SqliteTransaction tx,string id){
        using var c=Query(db,tx,"SELECT "+Columns+" FROM peer_loans WHERE id=$i",("$i",id));
        using var r=c.ExecuteReader();return r.Read()?Read(r):null;
    }
    public void Offer(string borrower,string save,string lender,string id,string lot,int principal,int total,long due){
        Key(save);Key(id);Key(lot);Key(lender);
        Require(lender!=borrower&&principal is >0 and <=1000000&&total>=principal&&total<=1000000,"请核对借款人、本金和应还额（最多一百万点）。");
        using var db=accounts.Open();using var tx=db.BeginTransaction();
        var old=Find(db,tx,id);
        if(old!=null){Require(old.Borrower==borrower&&old.BorrowerSave==save&&old.Lender==lender&&old.Lot==lot&&old.Principal==principal&&old.Total==total&&old.Due==due,"同号借条的条款不同。");return;}
        long now=clock();Require(due>=now+60&&due<=now+30*86400,"还款期限须在一分钟至三十天内。");
        using(var count=Query(db,tx,"SELECT COUNT(*) FROM peer_loans WHERE (borrower=$b OR lender=$l) AND state='offer'",("$b",borrower),("$l",lender)))
            Require(Convert.ToInt32(count.ExecuteScalar())<20,"待签借条太多，请先处理。");
        using var hold=Query(db,tx,"UPDATE market_listings SET state='pledged' WHERE id=$i AND seller=$b AND seller_save=$s AND state='listed' AND expires>$now RETURNING label",
            ("$i",lot),("$b",borrower),("$s",save),("$now",DateTimeOffset.FromUnixTimeSeconds(now).ToString("O")));
        string? label=hold.ExecuteScalar() as string;Require(label!=null,"押品已售出、下架或属于另一份存档。");
        using var insert=Query(db,tx,"INSERT INTO peer_loans(id,borrower,borrower_save,lender,lot,label,principal,total,due,state) VALUES($i,$b,$s,$l,$g,$label,$p,$t,$d,'offer')",
            ("$i",id),("$b",borrower),("$s",save),("$l",lender),("$g",lot),("$label",label!),("$p",principal),("$t",total),("$d",due));
        insert.ExecuteNonQuery();tx.Commit();
    }
    static void CloseNote(SqliteConnection db,SqliteTransaction tx,Note n,string state,int paid){
        bool foreclosed=state=="defaulted";
        using var release=Query(db,tx,"UPDATE market_listings SET state=$state,buyer=$buyer,buyer_save=$save WHERE id=$lot AND state='pledged'",
            ("$state",foreclosed?"foreclosed":"cancelled"),("$buyer",foreclosed?n.Lender:""),("$save",foreclosed?n.LenderSave:""),("$lot",n.Lot));
        Require(release.ExecuteNonQuery()==1,"押品账目需要核对。");
        using var close=Query(db,tx,"UPDATE peer_loans SET state=$state,paid=$p,collectible=$p,revision=revision+1 WHERE id=$id",("$state",state),("$p",paid),("$id",n.Id));close.ExecuteNonQuery();
    }
    public void Expire(){
        using var db=accounts.Open();using var tx=db.BeginTransaction();
        var due=new List<Note>();using(var c=Query(db,tx,"SELECT "+Columns+" FROM peer_loans WHERE state IN ('offer','active') AND due<=$now ORDER BY due LIMIT 128",("$now",clock())))
        using(var r=c.ExecuteReader()){while(r.Read())due.Add(Read(r));}
        foreach(var n in due)CloseNote(db,tx,n,n.State=="offer"?"expired":"defaulted",n.Paid);
        tx.Commit();
    }
    public Note Act(string who,string save,string id,long revision,string action,int amount){
        Key(save);Key(id);using var db=accounts.Open();using var tx=db.BeginTransaction();
        var n=Find(db,tx,id)??throw new WireFault("peer_loan","找不到这张借条。");
        bool borrower=n.Borrower==who&&n.BorrowerSave==save,lender=n.Lender==who&&(n.LenderSave==save||n.LenderSave.Length==0&&n.State=="offer");
        Require(borrower||lender,"这张借条属于其他账号或存档。");
        if(n.State is "active" or "offer" && n.Due<=clock()){
            CloseNote(db,tx,n,n.State=="active"?"defaulted":"expired",n.Paid);tx.Commit();throw new WireFault("peer_loan","借条已到期，请刷新账本。");
        }
        Require(revision==n.Revision,"借条有变，请重新核对。");
        if(action=="peerSign"){
            Require(lender&&n.State=="offer","只有出借人能签这张借条。");
            StakeLedger.Change(db,tx,who,save,-n.Principal);StakeLedger.Change(db,tx,n.Borrower,n.BorrowerSave,n.Principal);
            using var c=Query(db,tx,"UPDATE peer_loans SET state='active',lender_save=$s,revision=revision+1 WHERE id=$i",("$s",save),("$i",id));c.ExecuteNonQuery();
        }else if(action=="peerCancel"){
            Require(n.State=="offer","只能撤回或拒绝尚未签订的借条。");CloseNote(db,tx,n,"cancelled",0);
        }else if(action=="peerPay"){
            Require(borrower&&n.State=="active"&&amount>0&&amount<=n.Total-n.Paid,"请核对还款金额和借款存档。");
            StakeLedger.Change(db,tx,who,save,-amount);int paid=n.Paid+amount;
            if(paid==n.Total)CloseNote(db,tx,n,"repaid",paid);
            else{using var c=Query(db,tx,"UPDATE peer_loans SET paid=$p,revision=revision+1 WHERE id=$i",("$p",paid),("$i",id));c.ExecuteNonQuery();}
        }else if(action=="peerCollect"){
            Require(n.Collectible>0&&(borrower&&n.State=="defaulted"||lender&&n.State=="repaid"),"当前没有可领的款项。");
            StakeLedger.Change(db,tx,who,save,n.Collectible);
            using var c=Query(db,tx,"UPDATE peer_loans SET collectible=0,revision=revision+1 WHERE id=$i",("$i",id));c.ExecuteNonQuery();
        }else throw new WireFault("peer_loan","未知借条操作。");
        tx.Commit();return n;
    }
    public string Inspect(string account,string save,string id){
        Key(id);Key(save);using var db=accounts.Open();
        using var c=Query(db,null,"""
            SELECT m.payload FROM peer_loans p JOIN market_listings m ON p.lot=m.id
            WHERE p.id=$i AND ((p.borrower=$a AND p.borrower_save=$s) OR
               (p.lender=$a AND (p.lender_save=$s OR (p.lender_save='' AND p.state='offer'))))
            """,("$i",id),("$a",account),("$s",save));
        return c.ExecuteScalar() as string??throw new WireFault("peer_loan","这张借条不在当前账本中。");
    }
    public Note[] Page(string account,string save,int page){
        Key(save);Require(page>=0&&page<=100000,"页码无效。");using var db=accounts.Open();
        using var c=Query(db,null,"SELECT "+Columns+"""
             FROM peer_loans WHERE (borrower=$a AND borrower_save=$s) OR (lender=$a AND (lender_save=$s OR (lender_save='' AND state='offer')))
             ORDER BY CASE WHEN state IN ('offer','active') OR collectible>0 THEN 0 ELSE 1 END,due,id LIMIT 5 OFFSET $p
            """,("$a",account),("$s",save),("$p",page*4));
        using var r=c.ExecuteReader();var rows=new List<Note>();while(r.Read())rows.Add(Read(r));return rows.ToArray();
    }
}
