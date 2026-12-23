using System.Text.Json;
using Microsoft.AspNetCore.SignalR;

namespace Collivon.Collaboration;

// Atrium's suggestion queue. Anyone in the room proposes an instruction, and the driver sends or dismisses it.
internal sealed partial class Room
{
    Suggestion[] Suggestions()
    {
        using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT data FROM suggestions ORDER BY id DESC LIMIT 50";
        using var rows=cmd.ExecuteReader();
        List<Suggestion> result=[];
        while(rows.Read()) result.Add(JsonSerializer.Deserialize<Suggestion>(rows.GetString(0))!);
        return result.ToArray();
    }

    async Task Keep(Suggestion item)
    {
        using var cmd=db.CreateCommand();
        cmd.CommandText="INSERT INTO suggestions VALUES(@id,@data) ON CONFLICT(id) DO UPDATE SET data=excluded.data; DELETE FROM suggestions WHERE id<=@id-50";
        cmd.Parameters.AddWithValue("id",item.Id);
        cmd.Parameters.AddWithValue("data",JsonSerializer.Serialize(item));
        cmd.ExecuteNonQuery();
        await Team.SendAsync("Suggestions",Suggestions());
    }

    public async Task<bool> Suggest(string id,string text)
    {
        var author=Person(id).Name;
        if(run?.Agent==null || !Agents.Contains(run.Agent)) throw new HubException("이 방에서 Centaur 작업을 시작한 뒤 제안할 수 있습니다.");
        if(Drives(id)) throw new HubException("실행 제어권이 있으면 바로 지시할 수 있습니다.");
        if(string.IsNullOrWhiteSpace(text) || text.Length>2000 || text.Contains('\0')) throw new HubException("제안은 1~2,000자로 입력하세요.");
        var items=Suggestions();
        if(items.Count(s=>s.Status=="대기")>=20) throw new HubException("처리하지 않은 제안이 많습니다. 제어권자가 확인한 뒤 다시 보내세요.");
        await Keep(new(items.Select(s=>s.Id).DefaultIfEmpty().Max()+1,author,text.Trim(),DateTimeOffset.UtcNow));
        return true;
    }

    public async Task<bool> ResolveSuggestion(string id,int number,bool send,string? text,string? note,Dictionary<string,int>? versions)
    {
        RequireDriver(id);
        var item=Suggestions().FirstOrDefault(s=>s.Id==number) ?? throw new HubException("제안을 찾을 수 없습니다.");
        if(item.Status!="대기") throw new HubException("이미 처리한 제안입니다.");
        var by=Person(id).Name;
        if(!send)
        {
            note=note?.Trim().Replace('\0',' ') ?? "";
            await Keep(item with {Status="거절",By=by,Note=note.Length==0 ? null : note[..Math.Min(note.Length,500)]});
            return true;
        }
        var final=string.IsNullOrWhiteSpace(text) ? item.Text : text.Trim();
        if(cancellation==null)
        {
            if(run?.Agent==null || versions==null) throw new HubException("대화방 또는 프로젝트가 변경됐습니다. 동기화 후 다시 확인하세요.");
            await CentaurRun(id,channel,run.Agent,final,versions,null);
        }
        else if(run is {CanSteer:true} && Centaur.Agents.Contains(run.Agent)) await Direct(id,run.Id,final,item.Author);
        else throw new HubException("지금은 지시를 전달할 수 없습니다. 현재 작업이 끝난 뒤 보내세요.");
        await Keep(item with {Status="보냄",By=by,Sent=final==item.Text ? null : final});
        return true;
    }
}
