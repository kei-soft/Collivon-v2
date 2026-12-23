using Microsoft.Data.Sqlite;

namespace Collivon.Collaboration;

internal static class Restore
{
    sealed record MissingFile(string Room,string Hash,string Name,string Reason);
    const string MissingList="missing.json";

    // Returns how many attachments a new backup could not include.
    public static async Task<int> Objects(string snapshot,string source,bool restore,CancellationToken stop)
    {
        SqliteConnection Open(string file)
        {
            var db=new SqliteConnection(new SqliteConnectionStringBuilder {
                DataSource=Path.Combine(snapshot,file),Mode=SqliteOpenMode.ReadOnly,Pooling=false }.ToString());
            db.Open();
            return db;
        }
        static string Identity(SqliteConnection db)
        {
            using var cmd=db.CreateCommand();
            cmd.CommandText="SELECT uid FROM identity WHERE id=1";
            if(cmd.ExecuteScalar() is not string uid || !Guid.TryParseExact(uid,"N",out _))
                throw new IOException("잘못된 방 식별자");
            return uid;
        }
        var objects=Path.Combine(source,"objects");
        if(!restore) Directory.CreateDirectory(objects);
        using var team=Open("team.db");
        var root=Identity(team);
        var rooms=new Dictionary<string,(string Id,string File)> { ["general"]=(root,"team.db") };
        using var read=team.CreateCommand();
        read.CommandText="SELECT id,channel FROM spaces";
        using(var rows=read.ExecuteReader())
            while(rows.Read())
            {
                var file=$"space-{root}-{rows.GetInt64(0)}.db";
                using var db=Open(file);
                rooms.Add(rows.GetString(1),(Identity(db),file));
            }
        var files=new Dictionary<(string Room,string Hash),SharedFile>();
        read.CommandText="SELECT data FROM chat";
        using(var rows=read.ExecuteReader())
            while(rows.Read())
            {
                var post=System.Text.Json.JsonSerializer.Deserialize<Post>(rows.GetString(0));
                if(post?.File is not { } file) continue;
                if(file.Size is <1 or >SharedFile.Limit || !SharedFile.ValidName(file.Name) ||
                    !System.Text.RegularExpressions.Regex.IsMatch(file.Hash,@"\A[a-f0-9]{64}\z") ||
                    !rooms.TryGetValue(post.Channel,out var room)) throw new IOException("첨부 정보 오류");
                files[(room.Id,file.Hash)]=file;
            }
        async Task<byte[]> Verified(SharedFile file)
        {
            var path=Path.Combine(objects,file.Hash);
            if(new FileInfo(path).Length!=file.Size) throw new IOException("첨부 크기 오류");
            var data=await File.ReadAllBytesAsync(path,stop);
            if(SharedFile.Digest(data)!=file.Hash) throw new IOException("첨부 무결성 오류");
            return data;
        }
        var list=Path.Combine(source,MissingList);
        if(!restore)
        {
            var failed=new List<(string Room,SharedFile File,string Reason)>();
            var offline=false;
            foreach(var (key,file) in files)
            {
                var path=Path.Combine(objects,key.Hash);
                for(int attempt=1; !File.Exists(path); attempt++)
                {
                    if(offline) { failed.Add((key.Room,file,"저장소 연결 실패")); break; }
                    try { await File.WriteAllBytesAsync(path,await NodeSync.Attachment(key.Room,file,null,stop),stop); }
                    catch(Microsoft.AspNetCore.SignalR.HubException e)
                    {
                        if(e.InnerException is Amazon.S3.AmazonS3Exception {StatusCode:System.Net.HttpStatusCode.NotFound})
                        { failed.Add((key.Room,file,"저장소에 파일 없음")); break; }
                        if(e.InnerException is InvalidDataException) { failed.Add((key.Room,file,"크기 또는 해시 불일치")); break; }
                        offline=attempt>=2 || !NodeSync.Configured;
                    }
                }
            }
            // Another room may have supplied the same content later.
            var missing=failed.Where(f=>!File.Exists(Path.Combine(objects,f.File.Hash)))
                .Select(f=>new MissingFile(f.Room,f.File.Hash,f.File.Name,f.Reason)).ToArray();
            if(missing.Length>0)
                await File.WriteAllTextAsync(list,System.Text.Json.JsonSerializer.Serialize(missing,new System.Text.Json.JsonSerializerOptions
                    { WriteIndented=true, Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }),stop);
            return missing.Length;
        }
        if(File.Exists(list))
        {
            var known=System.Text.Json.JsonSerializer.Deserialize<MissingFile[]>(await File.ReadAllTextAsync(list,stop)) ?? [];
            foreach(var entry in known) files.Remove((entry.Room,entry.Hash));
            Console.WriteLine($"첨부 {known.Length}개는 백업에 없습니다 · {MissingList}을 확인하세요.");
        }
        foreach(var file in files.Values) await Verified(file);
        foreach(var (key,file) in files)
            await NodeSync.Attachment(key.Room,file,await Verified(file),stop);
        // Project objects are content-addressed copies of the exported text.
        if(NodeSync.Configured && Directory.Exists(objects))
            foreach(var (id,path) in rooms.Values)
            {
                using var db=Open(path);
                using var cmd=db.CreateCommand();
                cmd.CommandText="SELECT body FROM pages UNION SELECT body FROM versions";
                using var rows=cmd.ExecuteReader();
                while(rows.Read()) await NodeSync.Save(id,new("",0,rows.GetString(0)),stop);
            }
        return 0;
    }

    public static async Task Copy(string source, string destination)
    {
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        if (Path.Exists(target)) throw new IOException("이미 있는 경로에는 복구할 수 없습니다. 새 작업 공간 경로를 선택하세요.");
        var folder = Directory.CreateDirectory(target + ".import-" + Guid.NewGuid().ToString("N"));
        try
        {
            var files = new[] { ("team.db","pages"), ("accounts.db","users") }
                .Concat(Directory.EnumerateFiles(source, "space-*.db").Select(path => (Path.GetFileName(path), "pages")));
            foreach (var (file, table) in files)
            {
                using var original = new SqliteConnection(new SqliteConnectionStringBuilder {
                    DataSource = Path.GetFullPath(Path.Combine(source,file)), Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
                original.Open();
                using var verify = original.CreateCommand();
                verify.CommandText = "PRAGMA quick_check";
                if (verify.ExecuteScalar() as string != "ok") throw new IOException(file + " 무결성 확인 실패");
                verify.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name=$table";
                verify.Parameters.AddWithValue("$table", table);
                if (verify.ExecuteScalar() == null) throw new IOException(file + " 백업 형식을 확인하세요.");
                using var restored = new SqliteConnection(new SqliteConnectionStringBuilder {
                    DataSource = Path.Combine(folder.FullName,file), Pooling = false }.ToString());
                restored.Open();
                original.BackupDatabase(restored);
                if (file == "accounts.db")
                {
                    using var reset = restored.CreateCommand();
                    reset.CommandText = "DELETE FROM invites; INSERT INTO audit(actor,action,detail,time) VALUES('server','백업 복구','초대 무효화',datetime('now'))";
                    reset.ExecuteNonQuery();
                }
            }
            await Objects(folder.FullName,source,true,CancellationToken.None);
            Directory.Move(folder.FullName,target);
            Console.WriteLine($"복구 완료 · COLLIVON_TEAM_HOME={target}");
        }
        finally { if (Directory.Exists(folder.FullName)) folder.Delete(true); }
    }
}
