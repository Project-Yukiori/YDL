using System.Text.Json;

internal interface IMcpBridge
{
    string ServerName { get; }
    IReadOnlyDictionary<string, object> Tools { get; }
    object Call(string name, JsonElement args, bool structured);
}

sealed class McpServer(IMcpBridge bridge)
{
    static readonly string[] Versions=["2025-11-25","2025-06-18","2025-03-26","2024-11-05"];
    public static readonly JsonSerializerOptions Wire=new(JsonSerializerDefaults.Web);
    static readonly JsonElement Empty=JsonSerializer.SerializeToElement(new { });
    string? version;
    bool ready;

    static object Error(object? id,int code,string message) => new { jsonrpc="2.0",id,error=new { code,message } };

    static bool Text(JsonElement item,string key,out string text)
    {
        text="";
        if (!item.TryGetProperty(key,out var value) || value.ValueKind!=JsonValueKind.String) return false;
        text=value.GetString()!;
        return true;
    }

    object? Handle(JsonElement message)
    {
        if (message.ValueKind!=JsonValueKind.Object || !Text(message,"jsonrpc",out var rpc) || rpc!="2.0" ||
            !Text(message,"method",out var method) ||
            message.EnumerateObject().Any(k=>k.Name is not ("jsonrpc" or "id" or "method" or "params")))
            return Error(null,-32600,"Invalid Request");
        bool request=message.TryGetProperty("id",out var id);
        if (request && id.ValueKind!=JsonValueKind.String && !(id.ValueKind==JsonValueKind.Number && id.TryGetInt64(out _)))
            return Error(null,-32600,"Invalid Request");
        // Materialize the id before a possible write. Invalid escaped strings cannot be echoed.
        if (request && id.ValueKind==JsonValueKind.String) _=id.GetString();
        object Ok(object result) => new { jsonrpc="2.0",id,result };
        object Invalid() => Error(id,-32602,"Invalid params");
        if (!message.TryGetProperty("params",out var p)) p=Empty;
        if (!request)
        {
            if (method=="notifications/initialized" && version!=null && p.ValueKind==JsonValueKind.Object) ready=true;
            return null;
        }
        if (p.ValueKind!=JsonValueKind.Object) return Invalid();
        if (method=="ping") return Ok(Empty);
        if (method=="initialize")
        {
            if (version!=null) return Error(id,-32600,"Already initialized");
            if (!Text(p,"protocolVersion",out var requested) ||
                !p.TryGetProperty("capabilities",out var caps) || caps.ValueKind!=JsonValueKind.Object ||
                !p.TryGetProperty("clientInfo",out var client) || client.ValueKind!=JsonValueKind.Object ||
                !Text(client,"name",out _) || !Text(client,"version",out _)) return Invalid();
            version=Versions.Contains(requested) ? requested : Versions[0];
            return Ok(new { protocolVersion=version,capabilities=new { tools=new { listChanged=false } },
                serverInfo=new { name=bridge.ServerName,version="1.0.0" } });
        }
        if (!ready) return Error(id,-32002,"Not initialized");
        switch (method)
        {
            case "tools/list":
                if (p.TryGetProperty("cursor",out _)) return Invalid();
                return Ok(new { tools=bridge.Tools.Values });
            case "tools/call":
                if (p.EnumerateObject().Any(k=>k.Name is not ("name" or "arguments" or "_meta")) ||
                    !Text(p,"name",out var name) || !bridge.Tools.ContainsKey(name)) return Invalid();
                if (!p.TryGetProperty("arguments",out var args)) args=Empty;
                if (args.ValueKind!=JsonValueKind.Object) return Invalid();
                return Ok(bridge.Call(name,args,version is "2025-11-25" or "2025-06-18"));
            default: return Error(id,-32601,"Method not found");
        }
    }

    // MCP stdio frames are UTF-8 JSON lines. Drain an oversized line before accepting another request.
    void Serve(Stream input,Stream output)
    {
        var utf8=new System.Text.UTF8Encoding(false,true);
        byte[] line=new byte[1024*1024];
        int length=0;
        bool overflow=false;
        void Reply(object? value)
        {
            if (value==null) return;
            output.Write(JsonSerializer.SerializeToUtf8Bytes(value,Wire));
            output.WriteByte((byte)'\n');
            output.Flush();
        }
        using var reader=new BufferedStream(input);
        int c;
        while ((c=reader.ReadByte())>=0)
        {
            if (c!='\n')
            {
                if (length<line.Length) line[length++]=(byte)c;
                else overflow=true;
                continue;
            }
            if (overflow) Reply(Error(null,-32600,"Line too long"));
            else try
            {
                utf8.GetCharCount(line,0,length);
                using var doc=JsonDocument.Parse(line.AsMemory(0,length),new JsonDocumentOptions { AllowDuplicateProperties=false });
                Reply(Handle(doc.RootElement));
            }
            catch (Exception ex) when (ex is JsonException or System.Text.DecoderFallbackException)
            { Reply(Error(null,-32700,"Parse error")); }
            catch (InvalidOperationException) { Reply(Error(null,-32600,"Invalid Request")); }
            length=0;
            overflow=false;
        }
    }

    public static int Run(string[] args, ExternalPmx? selection = null)
    {
        try
        {
            IMcpBridge bridge=args is [_,"--director",..]
                ? new McpDirector(args, selection)
                : new McpBridge(args, selection);
            var server=new McpServer(bridge);
            server.Serve(Console.OpenStandardInput(),Console.OpenStandardOutput());
            return 0;
        }
        catch (Exception)
        {
            Console.Error.WriteLine("YDL MCP unavailable. Check local project, policy, launch arguments and stdio.");
            return 2;
        }
    }
}
