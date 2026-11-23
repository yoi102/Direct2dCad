using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.IO.Dxf;

public sealed record CadDxfResult(CadDocument Document,int Imported,IReadOnlyDictionary<string,int> Unsupported);
public sealed class CadDxfUnitRequiredException(int declaredCode) : IOException("DXF units are missing or unsupported. Choose the source drawing unit once before importing.")
{public int DeclaredCode {get;}=declaredCode;}
/// <summary>
/// Import budgets, also applied to export so the app can always reopen what it writes. MaximumEntities counts DXF objects
/// (entity, block and table records). The other two are sized so a file of that many objects fits: our export averages
/// 16-25 groups and 12-16 bytes per group for simple entities (AutoCAD writes slightly more), so 32 groups and 512 bytes
/// per object leave room for polylines and text. Reading a file at these limits needs about 1-2 GB of memory.
/// </summary>
public sealed record CadDxfLimits(long MaximumBytes=256L*1024*1024,int MaximumGroups=16_000_000,int MaximumEntities=500_000,int MaximumBlockDepth=32);

/// <summary>Bounded ASCII DXF exchange, exported as R2004. Unsupported or invalid objects are skipped and reported; invalid structure is rejected.</summary>
public sealed partial class CadDxfStorage
{
    public CadDxfLimits Limits {get;init;}=new();
    private static readonly CultureInfo Culture=CultureInfo.InvariantCulture;
    private const string PaperSpaceContent="Paper space layout content";
    // Line is the 1-based line of the group code, or 0 for groups synthesized while folding legacy polylines.
    private readonly record struct Pair(int Code,string Value,int Line=0);
    private sealed record Record(string Type,List<Pair> Values)
    {
        public string Get(int code,string fallback="")
        {foreach(var p in Values)if(p.Code==code)return p.Value;return fallback;}
        public Pair? Find(int code)
        {foreach(var p in Values)if(p.Code==code)return p;return null;}
        public double Number(int code,double fallback=0)=>Find(code) is { } p && p.Value.Length>0?Parse(p,Type):fallback;
        public int Integer(int code,int fallback=0)
        {
            var value=Number(code,fallback);
            if(value!=Math.Truncate(value) || value<int.MinValue || value>int.MaxValue)throw new InvalidDataException($"Invalid DXF integer in {Type}, group {code}{Where(Find(code))}.");
            return (int)value;
        }
    }
    // Invariant Float style: a locale-formatted "1,5" is rejected instead of being read as 15.
    private static double Parse(Pair p,string type)=>double.TryParse(p.Value,NumberStyles.Float,Culture,out var n)&&double.IsFinite(n)?n:
        throw new InvalidDataException($"Invalid DXF number \"{(p.Value.Length>32?p.Value[..32]+"...":p.Value)}\" in {type}, group {p.Code}{Where(p)}.");
    private static string Where(Pair? p)=>p is {Line:>0} l?$", near line {l.Line}":"";
    private static void Count(Dictionary<string,int> report,string key)=>report[key]=report.GetValueOrDefault(key)+1;
    public Task<CadDxfResult> ImportAsync(string path,CadUnit? sourceUnit=null,CancellationToken token=default)=>Task.Run(()=>Import(path,sourceUnit,token),token);

    public CadDxfResult Import(string path,CadUnit? sourceUnit=null,CancellationToken token=default)
    {
        byte[] bytes;
        using(var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read))
        {
            if(stream.Length>Limits.MaximumBytes)throw new InvalidDataException("DXF exceeds the file budget.");
            bytes=new byte[stream.Length];stream.ReadExactly(bytes);
        }
        var encoding=DetectEncoding(bytes);
        using var reader=new StreamReader(new MemoryStream(bytes,false),encoding,true);
        var pairs=new List<Pair>();string? line;var lineNumber=0;
        try
        {
            while((line=reader.ReadLine()) is not null)
            {
                token.ThrowIfCancellationRequested();var codeLine=++lineNumber;
                if(line.Length>65536 || !int.TryParse(line.Trim(),NumberStyles.AllowLeadingWhite|NumberStyles.AllowTrailingWhite|NumberStyles.AllowLeadingSign,Culture,out var code) || code is <0 or >1071)throw new InvalidDataException($"Invalid or binary DXF group stream near line {codeLine}.");
                var value=reader.ReadLine()??throw new InvalidDataException("Truncated DXF group pair.");lineNumber++;
                if(value.Length>65536 || pairs.Count>=Limits.MaximumGroups)throw new InvalidDataException("DXF exceeds its group/text budget.");
                pairs.Add(new(code,value.TrimEnd(),codeLine));
            }
        }
        catch(DecoderFallbackException ex){throw new InvalidDataException($"DXF text is not valid {encoding.WebName}.",ex);}
        var sections=new Dictionary<string,List<Pair>>(StringComparer.OrdinalIgnoreCase);
        var end=false;
        for(var i=0;i<pairs.Count;)
        {
            token.ThrowIfCancellationRequested();var pair=pairs[i++];
            if(pair is {Code:0,Value:"EOF"}){end=true;if(i!=pairs.Count)throw new InvalidDataException("Trailing data after DXF EOF.");break;}
            if(pair.Code!=0 || pair.Value!="SECTION" || i>=pairs.Count || pairs[i].Code!=2)throw new InvalidDataException("Expected a DXF SECTION.");
            var name=pairs[i++].Value;var contents=new List<Pair>();
            while(i<pairs.Count && pairs[i] is not {Code:0,Value:"ENDSEC"})contents.Add(pairs[i++]);
            if(i==pairs.Count || !sections.TryAdd(name,contents))throw new InvalidDataException("Truncated or repeated DXF section.");i++;
        }
        if(!end || !sections.ContainsKey("ENTITIES"))throw new InvalidDataException("DXF is incomplete.");
        var header=sections.GetValueOrDefault("HEADER")??[];
        string Header(string key)=>header.SkipWhile(p=>p.Code!=9 || p.Value!=key).Skip(1).Select(p=>p.Value).FirstOrDefault()??"";
        var version=Header("$ACADVER");
        if(version.Length>0 && version is not ("AC1009" or "AC1015" or "AC1018" or "AC1021" or "AC1024" or "AC1027" or "AC1032"))throw new InvalidDataException("Unsupported DXF version: "+version);
        var unitCode=int.TryParse(Header("$INSUNITS"),NumberStyles.Integer,Culture,out var declared)?declared:0;
        var unit=sourceUnit??UnitFromCode(unitCode)??throw new CadDxfUnitRequiredException(unitCode);
        if(!Enum.IsDefined(unit) || unit==CadUnit.Unitless)throw new CadDxfUnitRequiredException(unitCode);
        var factor=CadUnitConversion.ToMillimeters(1,unit);var document=CadDocument.Create(Path.GetFileNameWithoutExtension(path));document.DocumentSettings.SetUnit(unit);
        var report=new Dictionary<string,int>();var layers=new Dictionary<string,LayerId>(StringComparer.OrdinalIgnoreCase){["0"]=LayerId.Default};
        // Keys are normalized the way CreateLayer stores names, so " A" and "A" are one layer and a blank name is layer 0.
        LayerId Layer(string name)
        {
            name=Decode(name).Trim();if(name.Length==0)name="0";if(layers.TryGetValue(name,out var id))return id;
            return layers[name]=document.Layers.Values.FirstOrDefault(l=>string.Equals(l.Name,name,StringComparison.OrdinalIgnoreCase))?.Id??document.CreateLayer(name,CadColor.White,CadLineWeight.Default);
        }
        var total=0;
        List<Record> Records(IEnumerable<Pair> contents)
        {
            var result=new List<Record>();Record? current=null;
            foreach(var p in contents)
            {
                token.ThrowIfCancellationRequested();
                if(p.Code==0){if(++total>Limits.MaximumEntities)throw new InvalidDataException("DXF exceeds its object budget.");current=new(p.Value,[]);result.Add(current);}
                else current?.Values.Add(p);
            }
            return result;
        }
        var layerLineTypes=new Dictionary<LayerId,string>();
        foreach(var record in Records(sections.GetValueOrDefault("TABLES")??[]))
        {
            if(record.Type!="LAYER")continue;
            var layer=document.GetLayer(Layer(record.Get(2,"0")));var flags=record.Integer(70);layer.SetVisible(record.Number(62,7)>=0);layer.SetFrozen((flags&1)!=0);layer.SetLocked((flags&4)!=0);
            layer.SetColor(ReadColor(record));
            ReportColor(record,report);
            layerLineTypes[layer.Id]=record.Get(6,"CONTINUOUS").ToUpperInvariant();
            if(record.Number(370)>0)layer.SetLineWeight(new(record.Number(370)/100));
        }
        var blocks=new Dictionary<string,BlockId>(StringComparer.OrdinalIgnoreCase);
        var blockItems=new Dictionary<string,List<Record>>(StringComparer.OrdinalIgnoreCase);var blockRecords=Records(sections.GetValueOrDefault("BLOCKS")??[]);string? active=null;
        CadPointD Point(Record r,int x=10)=>new(r.Number(x)*factor,r.Number(x+10)*factor);
        foreach(var r in blockRecords)
        {
            if(r.Type=="BLOCK")
            {
                active=Decode(r.Get(2)).Trim();if(active.Length==0 || blockItems.ContainsKey(active))throw new InvalidDataException("Invalid or duplicate block name.");
                blockItems[active]=[];
                // *U blocks are anonymous copies (dynamic blocks, arrays) placed by ordinary INSERTs. Other * blocks are
                // spaces or belong to DIMENSION/HATCH/TABLE objects, which are reported themselves.
                if(!active.StartsWith('*') || IsAnonymousBlock(active))blocks[active]=document.CreateBlockDefinition(active,Point(r));
            }
            else if(r.Type=="ENDBLK")active=null;
            else if(active is not null)blockItems[active].Add(r);
        }
        if(active is not null)throw new InvalidDataException("Unterminated DXF block.");
        foreach(var name in blockItems.Keys.ToArray())blockItems[name]=MergeLegacyPolylines(blockItems[name]);
        var blockDepths=new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
        int CheckBlock(string name,HashSet<string> visiting)
        {
            token.ThrowIfCancellationRequested();
            if(blockDepths.TryGetValue(name,out var completed))return completed;
            if(visiting.Count>=Limits.MaximumBlockDepth || !visiting.Add(name))throw new InvalidDataException("DXF block graph is cyclic or too deep.");
            var depth=1;
            foreach(var insert in blockItems[name].Where(r=>r.Type=="INSERT"))
            {var child=Decode(insert.Get(2)).Trim();if(blockItems.ContainsKey(child))depth=Math.Max(depth,1+CheckBlock(child,visiting));}
            visiting.Remove(name);
            if(depth>Limits.MaximumBlockDepth)throw new InvalidDataException("DXF block graph is too deep.");
            return blockDepths[name]=depth;
        }
        foreach(var name in blocks.Keys)CheckBlock(name,[]);
        var imported=0;
        void Restore(Record r,BlockId owner)
        {
            token.ThrowIfCancellationRequested();
            if(r.Number(67)!=0)
            {
                // Viewport 1 is the paper sheet itself, which every initialized layout has; it is not content.
                if(r.Type!="VIEWPORT" || r.Get(69)!="1")Count(report,PaperSpaceContent);
                return;
            }
            // A 2D entity drawn with extrusion (0,0,-1) is a mirrored copy: AutoCAD's MIRROR produces it routinely.
            // Its OCS maps (x,y) to world (-x,y). LINE and SPLINE coordinates are already in world space.
            var normalX=r.Number(210);var normalY=r.Number(220);var normalZ=r.Number(230,1);
            var planar=Math.Abs(normalX)<1e-9 && Math.Abs(normalY)<1e-9 && Math.Abs(Math.Abs(normalZ)-1)<1e-9;
            var mirrored=planar && normalZ<0;
            if(r.Number(30)!=0 || r.Number(31)!=0 || r.Number(38)!=0 || r.Number(39)!=0 || !planar ||
               mirrored && r.Type is not ("LINE" or "SPLINE" or "CIRCLE" or "ARC" or "ELLIPSE" or "LWPOLYLINE"))
            {Count(report,"3D/extrusion");return;}
            var ocsX=mirrored?-1d:1d;
            CadPointD Ocs(Record source)=>new(ocsX*source.Number(10)*factor,source.Number(20)*factor);
            var layer=Layer(r.Get(8,"0"));CadEntity? entity=null;
            // An entity the model rejects is skipped and reported; only malformed numbers and file structure abort the import.
            try
            {
            switch(r.Type)
            {
                case "SPLINE":
                    if (r.Values.Any(v => v.Code is 30 or 31 && Parse(v, r.Type) != 0))
                    { Count(report, "3D/extrusion"); return; }
                    double[] Values(int code) => r.Values.Where(v => v.Code == code).Select(v => Parse(v, r.Type)).ToArray();
                    var xs = Values(10); var ys = Values(20); var zs = Values(30);
                    var knots = Values(40); var weights = Values(41);
                    if (xs.Length != r.Integer(73) || ys.Length != xs.Length || zs.Length != 0 && zs.Length != xs.Length ||
                        knots.Length != r.Integer(72) || weights.Length != 0 && weights.Length != xs.Length ||
                        Values(11).Length != r.Integer(74) || Values(21).Length != r.Integer(74))
                    { Count(report, "Invalid SPLINE"); return; }
                    var flags = r.Integer(70);
                    var nurbs = new CadNurbsCurve(r.Integer(71), xs.Select((x, i) => new CadPointD(x * factor, ys[i] * factor)),
                        knots, weights.Length == 0 ? null : weights, (flags & 2) != 0);
                    entity = document.AddSpline(new CadSplineGeometry(nurbs, (flags & 3) != 0), layer);
                    break;
                case "LINE":entity=document.AddLine(Point(r),Point(r,11),layer);break;
                case "CIRCLE" or "ARC" when !(r.Number(40)>0):Count(report,r.Type+" with zero or negative radius");return;
                case "CIRCLE":entity=document.AddCircle(Ocs(r),r.Number(40)*factor,layer);break;
                case "ELLIPSE":
                    var major = Point(r,11); var majorLength = major.DistanceTo(default);
                    var ratio = r.Number(40); var ellipseStart = r.Number(41); var ellipseEnd = r.Number(42, Math.PI*2);
                    if (majorLength <= CadGeometryTolerance.Absolute || ratio <= 0 || ratio > 1 ||
                        ellipseEnd-ellipseStart > Math.PI*2+1e-10 || ellipseEnd-ellipseStart < -Math.PI*2-1e-10)
                    { Count(report, "Invalid ELLIPSE"); return; }
                    var ellipseSweep = Math.Abs(ellipseEnd-ellipseStart) >= Math.PI*2-1e-10 ? Math.PI*2 : CadPlanarPrimitive.PositiveAngle(ellipseEnd-ellipseStart);
                    // With a -Z normal the minor axis points the other way, so parameter t sits at world parameter -t.
                    if (mirrored) ellipseStart = -(ellipseStart + ellipseSweep);
                    if (ellipseSweep < 1e-12) { Count(report,"Degenerate ELLIPSE"); return; }
                    var ellipseRotation = Math.Atan2(major.Y,major.X);
                    if (ellipseSweep >= Math.PI*2-1e-10)
                    {
                        var ellipse = document.AddEllipse(Point(r),majorLength,majorLength*ratio,layer);
                        ellipse.SetRotation(ellipseRotation); entity=ellipse;
                    }
                    else
                    {
                        var ellipseArc = document.AddEllipseArc(Point(r),majorLength,majorLength*ratio,ellipseStart,ellipseSweep,layer);
                        ellipseArc.SetRotation(ellipseRotation); entity=ellipseArc;
                    }
                    break;
                case "ARC":
                    var start=r.Number(50)*Math.PI/180;var sweep=(((r.Number(51)-r.Number(50))%360+360)%360)*Math.PI/180;
                    if(sweep<1e-12){Count(report,"Degenerate ARC");return;}
                    // Mirroring maps OCS angle a to world angle pi-a, so the swept interval is reflected.
                    if(mirrored)start=Math.PI-start-sweep;
                    entity=document.AddArc(Ocs(r),r.Number(40)*factor,start,sweep,layer);break;
                case "LWPOLYLINE":
                    // Width is a display property; dropping the whole polyline lost board outlines and traces.
                    // Import the centre line and report that the width was not kept.
                    var wide=r.Values.Any(p=>p.Code is 40 or 41 or 43 && Math.Abs(Parse(p,r.Type))>1e-12);
                    var vertices=new List<(CadPointD Point,double Bulge)>();
                    for(var i=0;i<r.Values.Count;i++)
                    {
                        if(r.Values[i].Code!=10)continue;
                        var x=ocsX*Parse(r.Values[i],r.Type)*factor;double? y=null;var bulge=0d;
                        for(var j=i+1;j<r.Values.Count && r.Values[j].Code!=10;j++)
                        {if(r.Values[j].Code==20)y=Parse(r.Values[j],r.Type)*factor;if(r.Values[j].Code==42)bulge=ocsX*Parse(r.Values[j],r.Type);}
                        if(y is null || !double.IsFinite(x) || !double.IsFinite(y.Value) || !double.IsFinite(bulge)){Count(report,"Invalid polyline");return;}
                        vertices.Add((new(x,y.Value),bulge));
                    }
                    if(vertices.Count!=r.Integer(90) || vertices.Count<2){Count(report,"Invalid polyline");return;}
                    var closed=(r.Integer(70)&1)!=0;
                    if(vertices.All(v=>Math.Abs(v.Bulge)<1e-12))entity=document.AddPolyline(vertices.Select(v=>v.Point),closed,layer);
                    else
                    {
                        var segments=new List<CadCompositePathSegment>();
                        for(var i=0;i<(closed?vertices.Count:vertices.Count-1);i++)
                        {
                            var a=vertices[i];var b=vertices[(i+1)%vertices.Count].Point;
                            if(Math.Abs(a.Bulge)<1e-12)segments.Add(new CadCompositeLineSegment(b));
                            else
                            {
                                var chord=b-a.Point;var offset=(1-a.Bulge*a.Bulge)/(4*a.Bulge);
                                var center=new CadPointD((a.Point.X+b.X)/2-chord.Y*offset,(a.Point.Y+b.Y)/2+chord.X*offset);
                                segments.Add(new CadCompositeArcSegment(center,4*Math.Atan(a.Bulge)));
                            }
                        }
                        entity=document.AddCompositePath(vertices[0].Point,segments,closed,layer);
                    }
                    if(wide)Count(report,"Polyline width omitted");
                    break;
                case "TEXT":
                    if(r.Integer(72)!=0 || r.Integer(73)!=0 || r.Integer(71)!=0 || r.Number(51)!=0 || Math.Abs(r.Number(41,1)-1)>1e-12)
                    {Count(report,"TEXT alignment/shape");return;}
                    if(!(r.Number(40)>0)){Count(report,"TEXT with zero or negative height");return;}
                    entity=document.AddText(Decode(r.Get(1)),Point(r),r.Number(40)*factor,r.Number(50)*Math.PI/180,layer);
                    Count(report,"TEXT font substituted");break;
                case "INSERT":
                    if(r.Integer(70,1)!=1 || r.Integer(71,1)!=1){Count(report,"INSERT array (MINSERT)");return;}
                    var blockName=Decode(r.Get(2)).Trim();
                    if(!blocks.TryGetValue(blockName,out var definition)){Count(report,blockName.StartsWith('*')?"INSERT of a special anonymous block":"INSERT of a missing block");return;}
                    entity=document.AddBlockReference(definition,Point(r),layer,rotationRadians:r.Number(50)*Math.PI/180,scaleX:r.Number(41,1),scaleY:r.Number(42,1),ownerBlockId:owner);break;
                default:Count(report,r.Type);return;
            }
            }
            catch(ArgumentException)
            {
                if(entity is not null)document.RemoveEntity(entity.Id);
                Count(report,"Invalid "+r.Type);return;
            }
            if(entity.OwnerBlockId!=owner)document.MoveEntityToBlock(entity.Id,owner);
            entity.SetVisible(r.Integer(60)==0);
            ReportColor(r,report);
            if(r.Get(420).Length>0 || r.Integer(62,256) is not (0 or 256))
            {
                var style=document.CreateGraphicStyle("DXF-"+entity.Id.Value,ReadColor(r),CadLineWeight.Default,LineTypeId.Continuous);
                SetGraphicStyle(entity,style);entity.SetColorSource(CadColorSource.Explicit);
            }
            else if(r.Integer(62,256)==0)entity.SetColorSource(CadColorSource.ByBlock);
            if(r.Number(370)>0)entity.SetLineWeight(new(r.Number(370)/100));
            var ltype=r.Get(6,"BYLAYER").ToUpperInvariant();
            if(ltype=="BYLAYER")ltype=layerLineTypes.GetValueOrDefault(layer,"CONTINUOUS");
            var dash=ltype.ToUpperInvariant() switch {"DASHED"=>CadStrokeDashStyle.Dash,"DOTTED"=>CadStrokeDashStyle.Dot,"DASHDOT"=>CadStrokeDashStyle.DashDot,_=>CadStrokeDashStyle.Solid};
            if(ltype is not ("BYLAYER" or "BYBLOCK" or "CONTINUOUS" or "DASHED" or "DOTTED" or "DASHDOT"))Count(report,"Custom line type substituted");
            entity.SetStrokeStyle(entity.StrokeStyle with {DashStyle=dash});imported++;
        }
        foreach(var (name,id) in blocks)foreach(var r in blockItems[name])Restore(r,id);
        // R2000+ keeps the entities of every layout except the active one in *Paper_SpaceN blocks; paper space is not imported.
        foreach(var (name,items) in blockItems)if(name.StartsWith("*Paper_Space",StringComparison.OrdinalIgnoreCase))foreach(var r in items)if(r.Type!="VIEWPORT" || r.Get(69)!="1")Count(report,PaperSpaceContent);
        foreach(var r in MergeLegacyPolylines(Records(sections["ENTITIES"])))Restore(r,BlockId.ModelSpace);
        document.RefreshBlockReferenceBounds();return new(document,imported,report);
    }
    private static bool IsAnonymousBlock(string name)=>Regex.IsMatch(name,@"^\*U\d+$",RegexOptions.CultureInvariant|RegexOptions.IgnoreCase,TimeSpan.FromSeconds(1));

    private static CadUnit? UnitFromCode(int code)=>code switch {1=>CadUnit.Inch,2=>CadUnit.Foot,4=>CadUnit.Millimeter,5=>CadUnit.Centimeter,6=>CadUnit.Meter,9=>CadUnit.Mil,_=>null};
    private static int UnitCode(CadUnit unit)=>unit switch {CadUnit.Inch=>1,CadUnit.Foot=>2,CadUnit.Millimeter=>4,CadUnit.Centimeter=>5,CadUnit.Meter=>6,CadUnit.Mil=>9,_=>0};
    private static CadColor ReadColor(Record r)
    {
        if(r.Get(420).Length>0){var rgb=r.Integer(420);return CadColor.FromRgb((byte)(rgb>>16),(byte)(rgb>>8),(byte)rgb);}
        return Math.Abs(r.Integer(62,7)) switch {1=>CadColor.Red,2=>CadColor.FromRgb(255,255,0),3=>CadColor.Green,4=>CadColor.FromRgb(0,255,255),5=>CadColor.Blue,6=>CadColor.FromRgb(255,0,255),_=>CadColor.White};
    }
    private static void ReportColor(Record r,Dictionary<string,int> report)
    {
        if(r.Get(420).Length==0 && Math.Abs((long)r.Integer(62,7)) is >7 and <256)Count(report,"ACI color substituted");
    }
    static CadDxfStorage()=>Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <summary>
    /// DXF R2007+ is UTF-8. Older files use the ANSI code page named by $DWGCODEPAGE (for example GBK for
    /// ANSI_936 or Shift-JIS for ANSI_932), which AutoCAD writes for Chinese and Japanese drawings.
    /// </summary>
    internal static Encoding DetectEncoding(ReadOnlySpan<byte> bytes)
    {
        var utf8=new UTF8Encoding(false,true);
        if(bytes is [0xEF,0xBB,0xBF,..] || System.Text.Unicode.Utf8.IsValid(bytes))return utf8;
        // The header is ASCII, so a byte-preserving view is enough to find the declared code page.
        var head=Encoding.Latin1.GetString(bytes[..Math.Min(bytes.Length,1024*1024)]);
        var declared=Regex.Match(head,@"\$DWGCODEPAGE[ \t]*\r?\n[ \t]*3[ \t]*\r?\n[ \t]*([^\r\n]+)",RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1));
        var codePage=declared.Success?CodePageFromName(declared.Groups[1].Value.Trim()):null;
        codePage??=CultureInfo.CurrentCulture.TextInfo.ANSICodePage;
        try{return Encoding.GetEncoding(codePage.Value,EncoderFallback.ExceptionFallback,DecoderFallback.ExceptionFallback);}
        catch(Exception ex) when (ex is ArgumentException or NotSupportedException)
        {throw new InvalidDataException($"DXF code page {codePage} is not supported.",ex);}
    }

    private static int? CodePageFromName(string name)
    {
        var numbered=Regex.Match(name,@"^(?:ANSI|DOS|CP)_?(\d{3,5})$",RegexOptions.CultureInvariant|RegexOptions.IgnoreCase,TimeSpan.FromSeconds(1));
        if(numbered.Success)return int.Parse(numbered.Groups[1].Value,Culture);
        return name.ToUpperInvariant() switch {"GB2312"=>936,"BIG5"=>950,"KSC5601"=>949,"JOHAB"=>1361,"UTF8" or "UTF-8"=>65001,_=>null};
    }

    // \U+XXXX is a UTF-16 code unit; \M+nXXXX is a double-byte character from the AutoCAD MBCS table n.
    private static string Decode(string text)=>Regex.Replace(text,@"\\U\+([0-9A-Fa-f]{4})|\\M\+([1-5])([0-9A-Fa-f]{4})",m=>
    {
        if(m.Groups[1].Success)return ((char)int.Parse(m.Groups[1].Value,NumberStyles.HexNumber,Culture)).ToString();
        var codePage=m.Groups[2].Value switch {"1"=>932,"2"=>950,"3"=>949,"4"=>1361,_=>936};
        var value=int.Parse(m.Groups[3].Value,NumberStyles.HexNumber,Culture);
        try{return Encoding.GetEncoding(codePage).GetString(new byte[]{(byte)(value>>8),(byte)value});}
        catch(Exception ex) when (ex is ArgumentException or NotSupportedException){return m.Value;}
    },RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1));

    /// <summary>
    /// R12 and older writers store 2D polylines as POLYLINE, VERTEX..., SEQEND. They are folded into the
    /// equivalent LWPOLYLINE record so both forms share one import path. 3D polylines and meshes stay unsupported.
    /// </summary>
    private static List<Record> MergeLegacyPolylines(List<Record> records)
    {
        var result=new List<Record>(records.Count);
        for(var i=0;i<records.Count;i++)
        {
            var record=records[i];
            if(record.Type=="SEQEND")continue; // Terminates INSERT attributes or a polyline handled below.
            if(record.Type!="POLYLINE"){result.Add(record);continue;}
            var vertices=new List<Record>();
            while(i+1<records.Count && records[i+1].Type=="VERTEX")vertices.Add(records[++i]);
            var flags=record.Integer(70);
            if((flags&(8|16|32|64))!=0){result.Add(new("POLYLINE (3D/mesh)",record.Values));continue;}
            var values=record.Values.Where(p=>p.Code is not (10 or 20 or 30 or 40 or 41 or 66 or 70 or 71 or 72 or 73 or 74 or 75)).ToList();
            // The POLYLINE's own point only carries the elevation.
            var elevation=record.Number(30);if(elevation!=0)values.Add(new(38,elevation.ToString("R",Culture)));
            var width=Math.Abs(record.Number(40))+Math.Abs(record.Number(41));
            var count=0;
            foreach(var vertex in vertices)
            {
                // Spline frame control points are not on the curve; the fitted vertices are.
                if((vertex.Integer(70)&16)!=0)continue;
                values.Add(vertex.Find(10)??new(10,"0"));values.Add(vertex.Find(20)??new(20,"0"));
                if(vertex.Get(42).Length>0)values.Add(vertex.Find(42)!.Value);
                width+=Math.Abs(vertex.Number(40))+Math.Abs(vertex.Number(41));count++;
            }
            if(count<2){result.Add(new("Degenerate POLYLINE",record.Values));continue;}
            values.Add(new(70,((flags&1)!=0?1:0).ToString(Culture)));values.Add(new(90,count.ToString(Culture)));
            if(width>1e-12)values.Add(new(43,width.ToString("R",Culture)));
            result.Add(new("LWPOLYLINE",values));
        }
        return result;
    }
    private static string Encode(string text)
    {
        if(text.Length>65536)throw new InvalidDataException("DXF text exceeds the group budget.");
        var builder=new StringBuilder();foreach(var c in text)builder.Append(c is <' ' or >'~' || c=='\\'?"\\U+"+((int)c).ToString("X4",Culture):c.ToString());return builder.ToString();
    }

    private const string LineWeightRounded="Line weight rounded to a standard DXF value";
    private const string NameReplaced="Layer or block name changed to a valid DXF name";
    // DXF line weights are one of these hundredths of a millimetre; any other value, such as 33, is invalid.
    private static readonly int[] StandardLineWeights=[0,5,9,13,15,18,20,25,30,35,40,50,53,60,70,80,90,100,106,120,140,158,200,211];
    private static int LineWeightCode(double millimeters)=>StandardLineWeights.MinBy(w=>Math.Abs(w-millimeters*100));
    private static bool IsStandardLineWeight(double millimeters)=>Math.Abs(LineWeightCode(millimeters)-millimeters*100)<1e-6;
    private static string LossLabel(CadEntity e)=>e switch {CadShapeText=>"Shape text",CadImage=>"Raster image",CadOleObject=>"OLE object",CadCompositePath=>"Path with spline segments",_=>Describe(e)};
    private static string Describe(CadEntity e)
    {
        var name=e.GetType().Name;name=Regex.Replace(name.StartsWith("Cad",StringComparison.Ordinal)?name[3..]:name,"(?<=[a-z])(?=[A-Z])"," ",RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1));
        return name.Length==0?name:name[0]+name[1..].ToLowerInvariant();
    }
    // AutoCAD rejects these characters in symbol names; anonymous *U block names keep their asterisk.
    private static Dictionary<TKey,string> SymbolNames<TKey>(IEnumerable<(TKey Key,string Name)> items,bool blocks,params string[] reserved) where TKey:notnull
    {
        var used=new HashSet<string>(reserved,StringComparer.OrdinalIgnoreCase);var result=new Dictionary<TKey,string>();
        foreach(var (key,name) in items)
        {
            var clean=blocks && IsAnonymousBlock(name)?name:Regex.Replace(name,"[<>/\\\\\":;?*|,=`]","_",RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1));var unique=clean;
            for(var i=1;!used.Add(unique);i++)unique=clean+"_"+i.ToString(Culture);
            result[key]=unique;
        }
        return result;
    }
    private static Dictionary<LayerId,string> LayerNames(CadDocument doc)=>SymbolNames(doc.Layers.Values.Where(l=>l.Id!=LayerId.Default).Select(l=>(l.Id,l.Name)),false,"0");
    private static Dictionary<BlockId,string> BlockNames(CadDocument doc)
    {
        var names=doc.Blocks.Values.Where(b=>b.Kind==CadBlockKind.SystemSpace).ToDictionary(b=>b.Id,b=>b.Id==BlockId.ModelSpace?"*Model_Space":b.Id==BlockId.PaperSpace?"*Paper_Space":"*Paper_Space"+b.Id.Value.ToString(Culture));
        foreach(var (id,name) in SymbolNames(doc.Blocks.Values.Where(b=>b.Kind!=CadBlockKind.SystemSpace).Select(b=>(b.Id,b.Name)),true,[..names.Values]))names[id]=name;
        return names;
    }

    public IReadOnlyDictionary<string,int> AnalyzeExport(CadDocument doc,CancellationToken token=default)
    {
        var report=new Dictionary<string,int>();
        foreach(var e in doc.Entities.Values.Where(e=>!e.IsErased))
        {
            token.ThrowIfCancellationRequested();
            if(doc.GetBlock(e.OwnerBlockId).Kind==CadBlockKind.SystemSpace && e.OwnerBlockId!=BlockId.ModelSpace){Count(report,PaperSpaceContent);continue;}
            if(e is CadDimension)Count(report,"Dimension association flattened to strokes");
            else if(e is CadRegion region)
            {
                Count(report,region.Contours.Any(c=>c.Edges.Any(p=>p.IsEllipse)) ? "Region converted to exact boundary curves" : "Region converted to boundary polylines");
                if(region.FillStyleId is not null && !TryRegionSolidFill(doc,region,out _))Count(report,"Fill omitted");
            }
            else if(e is not (CadLine or CadCircle or CadArc or CadEllipse or CadEllipseArc or CadRectangle or CadPolyline or CadSpline or CadText or CadBlockReference or CadCompositePath) || e is CadCompositePath p && p.Segments.Any(s=>s is CadCompositeSplineSegment))Count(report,LossLabel(e));
            if(e is CadText t)Count(report,t.IsInverted?"TEXT font/effects":"TEXT font substituted");
            if(e.IsLocked)Count(report,"Entity lock omitted");
            if(e.StrokeStyle.StartCap!=CadStrokeCap.Flat || e.StrokeStyle.EndCap!=CadStrokeCap.Flat || e.StrokeStyle.DashCap!=CadStrokeCap.Flat || e.StrokeStyle.LineJoin!=CadStrokeLineJoin.Miter)Count(report,"Stroke caps/joins omitted");
            if(e.StrokeStyle.DashStyle==CadStrokeDashStyle.DashDotDot)Count(report,"DashDotDot substituted");
            if(e switch {CadCircle c=>c.FillStyleId,CadEllipse v=>v.FillStyleId,CadRectangle v=>v.FillStyleId,CadSpline s=>s.FillStyleId,CadPolyline p=>p.FillStyleId,CadCompositePath p=>p.FillStyleId,_=>null} is not null)Count(report,"Fill omitted");
            if(!e.UseLayerLineWeight && e.LineWeight is {IsByLayer:false} weight && !IsStandardLineWeight(weight.Value))Count(report,LineWeightRounded);
            var style=GraphicStyle(e)??doc.GetLayer(e.LayerId).DefaultGraphicStyleId;
            if(style is { } id && doc.TryGetStyle(id,out var value) && value is CadGraphicStyle g && g.LineTypeId!=LineTypeId.Continuous)Count(report,"Custom line type omitted");
        }
        foreach(var layer in doc.Layers.Values)if(!layer.LineWeight.IsByLayer && !IsStandardLineWeight(layer.LineWeight.Value))Count(report,LineWeightRounded);
        foreach(var (id,name) in LayerNames(doc))if(name!=doc.GetLayer(id).Name)Count(report,NameReplaced);
        foreach(var (id,name) in BlockNames(doc))if(doc.GetBlock(id).Kind!=CadBlockKind.SystemSpace && name!=doc.GetBlock(id).Name)Count(report,NameReplaced);
        if(doc.DocumentSettings.Unit==CadUnit.Unitless)Count(report,"Unitless drawing");return report;
    }

    public Task ExportAsync(CadDocument snapshot,string path,bool allowLoss=false,CadFileRevision? expected=null,CancellationToken token=default)=>Task.Run(()=>Export(snapshot,path,allowLoss,expected,token),token);
    public void Export(CadDocument doc,string path,bool allowLoss=false,CadFileRevision? expected=null,CancellationToken token=default)
    {
        if(!allowLoss && AnalyzeExport(doc,token).Count>0)throw new InvalidOperationException("DXF export has losses. Review the summary before writing.");
        path=Path.GetFullPath(path);expected??=new(path,false,0,"");if(!string.Equals(path,expected.FullPath,StringComparison.OrdinalIgnoreCase))throw new ArgumentException("Overwrite authorization belongs to another path.");expected.Verify();
        // $HANDSEED comes before every handle, so a dry run counts them. It also rejects budgets and bad numbers before a file exists.
        var extents=ModelExtents(doc,token);var handleSeed=Emit(doc,extents,null,null,0,token);
        var temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            using(var stream=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            using(var writer=new StreamWriter(stream,new UTF8Encoding(false)))
            {Emit(doc,extents,stream,writer,handleSeed,token);writer.Flush();if(stream.Length>Limits.MaximumBytes)throw new InvalidDataException("DXF export exceeds its byte budget.");stream.Flush(true);}
            token.ThrowIfCancellationRequested();expected.Verify();File.Move(temp,path,true);
        }
        catch
        {
            // A cleanup failure must not replace the reason the export failed.
            try{File.Delete(temp);}catch(Exception ex) when (ex is IOException or UnauthorizedAccessException){}
            throw;
        }
    }
    private static CadRectD ModelExtents(CadDocument doc,CancellationToken token)
    {
        double minX=double.PositiveInfinity,minY=double.PositiveInfinity,maxX=double.NegativeInfinity,maxY=double.NegativeInfinity;
        foreach(var e in doc.GetEntitiesInBlock(BlockId.ModelSpace))
        {
            token.ThrowIfCancellationRequested();if(e.IsErased)continue;var b=e.Bounds;
            if(b.IsEmpty || !double.IsFinite(b.MinX) || !double.IsFinite(b.MinY) || !double.IsFinite(b.MaxX) || !double.IsFinite(b.MaxY))continue;
            minX=Math.Min(minX,b.MinX);minY=Math.Min(minY,b.MinY);maxX=Math.Max(maxX,b.MaxX);maxY=Math.Max(maxY,b.MaxY);
        }
        return minX>maxX?CadRectD.FromLTRB(0,0,100,100):CadRectD.FromLTRB(minX,minY,maxX,maxY);
    }

    /// <summary>
    /// Writes a minimal R2004 file: handles with $HANDSEED, the nine symbol tables, ByBlock/ByLayer line types, and an
    /// OBJECTS section with the root dictionary, ACAD_GROUP, the Normal plot style and one LAYOUT per space. Without a writer it only counts and validates.
    /// </summary>
    /// <returns>The next free handle.</returns>
    private int Emit(CadDocument doc,CadRectD extents,FileStream? stream,StreamWriter? writer,int handleSeed,CancellationToken token)
    {
        var groups=0;var records=0;string? subject=null;
        void Pair(int code,object value)
        {
            token.ThrowIfCancellationRequested();if(++groups>Limits.MaximumGroups || stream?.Position>Limits.MaximumBytes)throw new InvalidDataException("DXF export exceeds its budget.");
            if(value is string text && text.Length>65536)throw new InvalidDataException("DXF text exceeds the group budget.");
            if(value is double number && !double.IsFinite(number))throw new InvalidDataException($"DXF export cannot write {subject??"the drawing"}: it has a non-finite coordinate or size.");
            if(code==0 && value is string type && type is not ("SECTION" or "ENDSEC" or "EOF") && ++records>Limits.MaximumEntities)throw new InvalidDataException("DXF export exceeds its record budget.");
            if(writer is null)return;
            writer.WriteLine(code.ToString(Culture));writer.WriteLine(value is double d?d.ToString("R",Culture):Convert.ToString(value,Culture));
        }
        void Section(string name){Pair(0,"SECTION");Pair(2,name);}
        var unit=doc.DocumentSettings.Unit;var factor=CadUnitConversion.FromMillimeters(1,unit);
        void Point(CadPointD p,int x=10){Pair(x,p.X*factor);Pair(x+10,p.Y*factor);Pair(x+20,0d);}
        var nextHandle=16;string Handle()=>(nextHandle++).ToString("X",Culture);
        var blocks=doc.Blocks.Values.ToArray();var blockNames=BlockNames(doc);var layerNames=LayerNames(doc);
        var spaces=blocks.Where(b=>b.Kind==CadBlockKind.SystemSpace).OrderBy(b=>b.Id==BlockId.ModelSpace?0:b.Id==BlockId.PaperSpace?1:2).ToArray();
        var blockHandles=blocks.ToDictionary(b=>b.Id,_=>Handle());var layoutHandles=spaces.ToDictionary(b=>b.Id,_=>Handle());
        string rootDictionary=Handle(),groupDictionary=Handle(),layoutDictionary=Handle(),plotStyleDictionary=Handle(),normalPlotStyle=Handle();
        string BlockName(CadBlockDefinition b)=>Encode(blockNames[b.Id]);
        string Table(string name,int count){var handle=Handle();Pair(0,"TABLE");Pair(2,name);Pair(5,handle);Pair(330,"0");Pair(100,"AcDbSymbolTable");Pair(70,count);return handle;}
        void TableRecord(string type,string subclass,string owner,string? handle=null,int handleCode=5){Pair(0,type);Pair(handleCode,handle??Handle());Pair(330,owner);Pair(100,"AcDbSymbolTableRecord");Pair(100,subclass);}
        Section("HEADER");Pair(9,"$ACADVER");Pair(1,"AC1018");Pair(9,"$DWGCODEPAGE");Pair(3,"ANSI_1252");Pair(9,"$HANDSEED");Pair(5,handleSeed.ToString("X",Culture));Pair(9,"$INSUNITS");Pair(70,UnitCode(unit));Pair(0,"ENDSEC");
        // LAYOUT and the plot style objects are class-based, so R2004 readers expect their CLASS entries.
        Section("CLASSES");
        foreach(var (name,cpp,count) in new[]{("ACDBDICTIONARYWDFLT","AcDbDictionaryWithDefault",1),("ACDBPLACEHOLDER","AcDbPlaceHolder",1),("LAYOUT","AcDbLayout",spaces.Length)})
        {Pair(0,"CLASS");Pair(1,name);Pair(2,cpp);Pair(3,"ObjectDBX Classes");Pair(90,0);Pair(91,count);Pair(280,0);Pair(281,0);}
        Pair(0,"ENDSEC");
        Section("TABLES");var vportTable=Table("VPORT",1);TableRecord("VPORT","AcDbViewportTableRecord",vportTable);Pair(2,"*Active");Pair(70,0);
        Pair(10,0d);Pair(20,0d);Pair(11,1d);Pair(21,1d);Pair(12,extents.Center.X*factor);Pair(22,extents.Center.Y*factor);Pair(13,0d);Pair(23,0d);Pair(14,10d);Pair(24,10d);Pair(15,10d);Pair(25,10d);
        Pair(16,0d);Pair(26,0d);Pair(36,1d);Pair(17,0d);Pair(27,0d);Pair(37,0d);Pair(40,Math.Max(Math.Max(extents.Height,extents.Width/1.5)*1.1,1e-6)*factor);Pair(41,1.5);Pair(42,50d);Pair(43,0d);Pair(44,0d);Pair(50,0d);Pair(51,0d);
        Pair(71,0);Pair(72,100);Pair(73,1);Pair(74,3);Pair(75,0);Pair(76,0);Pair(77,0);Pair(78,0);Pair(281,0);Pair(65,1);Pair(110,0d);Pair(120,0d);Pair(130,0d);Pair(111,1d);Pair(121,0d);Pair(131,0d);Pair(112,0d);Pair(122,1d);Pair(132,0d);Pair(79,0);Pair(146,0d);
        Pair(0,"ENDTAB");var ltypeTable=Table("LTYPE",6);
        foreach(var (name,description,pattern) in new[]{("ByBlock","",Array.Empty<double>()),("ByLayer","",Array.Empty<double>()),("Continuous","Solid line",Array.Empty<double>()),("DASHED","Dashed",new[]{4d,-2}),("DOTTED","Dotted",new[]{0d,-2}),("DASHDOT","Dash dot",new[]{4d,-2,0,-2})})
        {TableRecord("LTYPE","AcDbLinetypeTableRecord",ltypeTable);Pair(2,name);Pair(70,0);Pair(3,description);Pair(72,65);Pair(73,pattern.Length);Pair(40,pattern.Sum(Math.Abs));foreach(var dash in pattern){Pair(49,dash);Pair(74,0);}}
        Pair(0,"ENDTAB");var layerTable=Table("LAYER",doc.Layers.Count);
        string LayerName(LayerId id)=>id==LayerId.Default?"0":Encode(layerNames[id]);
        foreach(var layer in doc.Layers.Values)
        {TableRecord("LAYER","AcDbLayerTableRecord",layerTable);Pair(2,LayerName(layer.Id));Pair(70,(layer.IsFrozen?1:0)|(layer.IsLocked?4:0));Pair(62,layer.IsVisible?7:-7);Pair(420,(layer.Color.R<<16)|(layer.Color.G<<8)|layer.Color.B);Pair(6,"Continuous");Pair(370,layer.LineWeight.IsByLayer?-3:LineWeightCode(layer.LineWeight.Value));Pair(390,normalPlotStyle);}
        Pair(0,"ENDTAB");var styleTable=Table("STYLE",1);var standardStyle=Handle();TableRecord("STYLE","AcDbTextStyleTableRecord",styleTable,standardStyle);Pair(2,"Standard");Pair(70,0);Pair(40,0d);Pair(41,1d);Pair(50,0d);Pair(71,0);Pair(42,2.5);Pair(3,"txt");Pair(4,"");Pair(0,"ENDTAB");
        Table("VIEW",0);Pair(0,"ENDTAB");Table("UCS",0);Pair(0,"ENDTAB");
        var appTable=Table("APPID",1);TableRecord("APPID","AcDbRegAppTableRecord",appTable);Pair(2,"ACAD");Pair(70,0);Pair(0,"ENDTAB");
        // DIMSTYLE records carry their handle in group 105.
        var dimTable=Table("DIMSTYLE",1);var standardDimension=Handle();Pair(100,"AcDbDimStyleTable");Pair(71,1);Pair(340,standardDimension);
        TableRecord("DIMSTYLE","AcDbDimStyleTableRecord",dimTable,standardDimension,105);Pair(2,"Standard");Pair(70,0);Pair(340,standardStyle);Pair(0,"ENDTAB");
        var blockTable=Table("BLOCK_RECORD",blocks.Length);
        foreach(var block in blocks){TableRecord("BLOCK_RECORD","AcDbBlockTableRecord",blockTable,blockHandles[block.Id]);Pair(2,BlockName(block));Pair(340,layoutHandles.GetValueOrDefault(block.Id,"0"));Pair(70,UnitCode(unit));Pair(280,1);Pair(281,0);}
        Pair(0,"ENDTAB");Pair(0,"ENDSEC");
        var entityOwner=blockHandles[BlockId.ModelSpace];
        void Common(CadEntity e,string type,CadColor? fillColor=null)
        {
            Pair(0,type);Pair(5,Handle());Pair(330,entityOwner);Pair(100,"AcDbEntity");Pair(8,LayerName(e.LayerId));Pair(60,e.IsVisible?0:1);
            if(fillColor is { } fill){Pair(420,(fill.R<<16)|(fill.G<<8)|fill.B);if(fill.A!=255)Pair(440,0x02000000|(255-fill.A));}
            else if(e.ColorSource==CadColorSource.Explicit){var style=GraphicStyle(e);var color=style is { } id && doc.TryGetStyle(id,out var s) && s is CadGraphicStyle g?g.StrokeColor:doc.GetLayer(e.LayerId).Color;Pair(420,(color.R<<16)|(color.G<<8)|color.B);}
            else Pair(62,e.ColorSource==CadColorSource.ByBlock?0:256);
            Pair(370,e.UseLayerLineWeight || e.LineWeight is {IsByLayer:true}?-1:LineWeightCode(e.LineWeight?.Value??.18));
            Pair(6,e.StrokeStyle.DashStyle switch {CadStrokeDashStyle.Dash=>"DASHED",CadStrokeDashStyle.Dot=>"DOTTED",CadStrokeDashStyle.DashDot=>"DASHDOT",_=>"Continuous"});
            Pair(100,type switch {"SPLINE"=>"AcDbSpline","LINE"=>"AcDbLine","CIRCLE" or "ARC"=>"AcDbCircle","ELLIPSE"=>"AcDbEllipse","LWPOLYLINE"=>"AcDbPolyline","TEXT"=>"AcDbText","INSERT"=>"AcDbBlockReference","HATCH"=>"AcDbHatch",_=>throw new InvalidOperationException("Unsupported DXF class.")});
        }
        void Polyline(CadEntity e,IReadOnlyList<(CadPointD Point,double Bulge)> points,bool closed)
        {Common(e,"LWPOLYLINE");Pair(90,points.Count);Pair(70,closed?1:0);foreach(var v in points){Pair(10,v.Point.X*factor);Pair(20,v.Point.Y*factor);if(v.Bulge!=0)Pair(42,v.Bulge);}}
        void Spline(CadEntity e,int degree,IEnumerable<double> knots,IEnumerable<double> weights,IReadOnlyList<CadPointD> controls,bool closed,bool periodic,bool rational)
        {
            var knotValues=knots.ToArray();Common(e,"SPLINE");Pair(210,0);Pair(220,0);Pair(230,1);
            Pair(70,8 | (closed?1:0) | (periodic?2:0) | (rational?4:0));Pair(71,degree);Pair(72,knotValues.Length);Pair(73,controls.Count);Pair(74,0);
            foreach(var knot in knotValues)Pair(40,knot);foreach(var weight in weights)Pair(41,weight);foreach(var control in controls)Point(control);
        }
        void Rectangle(CadRectangle r)
        {
            var b=r.FrameBounds;var rx=r.CornerRadiusX;var ry=r.CornerRadiusY;var transform=r.GeometryTransform;
            CadPointD At(double x,double y)=>transform.TransformPoint(new(x,y));
            if(!r.HasRoundedCorners){Polyline(r,[(At(b.MinX,b.MinY),0),(At(b.MaxX,b.MinY),0),(At(b.MaxX,b.MaxY),0),(At(b.MinX,b.MaxY),0)],true);return;}
            // Counter-clockwise from the bottom edge, each corner is (arc start, frame corner, arc end); straight edges join them.
            var corners=new[]{(At(b.MaxX-rx,b.MinY),At(b.MaxX,b.MinY),At(b.MaxX,b.MinY+ry)),(At(b.MaxX,b.MaxY-ry),At(b.MaxX,b.MaxY),At(b.MaxX-rx,b.MaxY)),
                (At(b.MinX+rx,b.MaxY),At(b.MinX,b.MaxY),At(b.MinX,b.MaxY-ry)),(At(b.MinX,b.MinY+ry),At(b.MinX,b.MinY),At(b.MinX+rx,b.MinY))};
            bool Edge(int i)=>!CadGeometryTolerance.Coincident(corners[i].Item3,corners[(i+1)%4].Item1);
            if(Math.Abs(rx-ry)<=CadGeometryTolerance.For(Math.Max(rx,ry)))
            {
                var vertices=new List<(CadPointD,double)>();
                for(var i=0;i<4;i++){vertices.Add((corners[i].Item1,Math.Tan(Math.PI/8)));if(Edge(i))vertices.Add((corners[i].Item3,0));}
                Polyline(r,vertices,true);return;
            }
            // Bulges are circular, so elliptical corners become an exact closed rational quadratic spline:
            // each quarter ellipse is the affine image of a quarter circle (middle weight cos 45 degrees).
            var controls=new List<CadPointD>{corners[0].Item1};var weights=new List<double>{1};
            for(var i=0;i<4;i++)
            {
                controls.Add(corners[i].Item2);weights.Add(Math.Sqrt(.5));controls.Add(corners[i].Item3);weights.Add(1);
                var next=corners[(i+1)%4].Item1;if(Edge(i)){controls.Add(new((corners[i].Item3.X+next.X)/2,(corners[i].Item3.Y+next.Y)/2));weights.Add(1);controls.Add(next);weights.Add(1);}
            }
            var segments=(controls.Count-1)/2;
            Spline(r,2,new double[]{0,0,0}.Concat(Enumerable.Range(1,segments-1).SelectMany(k=>new double[]{k,k})).Concat([segments,segments,segments]),weights,controls,true,false,true);
        }
        void Region(CadRegion region)
        {
            if (region.Contours.Any(c=>c.Edges.Any(p=>p.IsEllipse)))
            {
                WriteEllipticalRegion(region, factor, TryRegionSolidFill(doc,region,out var solid) ? solid : null, Pair, Common, token);
                return;
            }
            var boundaries=region.Contours.Select(c=>RegionVertices(c,token)).ToArray();
            if(TryRegionSolidFill(doc,region,out var color))
            {
                // Standard non-associative SOLID HATCH; style 0 evaluates all loops by even-odd nesting.
                // Write the fill first so the independent stroked boundaries remain above it.
                Common(region,"HATCH",color);Point(default);Pair(210,0);Pair(220,0);Pair(230,1);
                Pair(2,"SOLID");Pair(70,1);Pair(71,0);Pair(91,boundaries.Length);
                foreach(var boundary in boundaries)
                {
                    Pair(92,2);Pair(72,boundary.Any(v=>v.Bulge!=0)?1:0);Pair(73,1);Pair(93,boundary.Count);
                    foreach(var v in boundary){Pair(10,v.Point.X*factor);Pair(20,v.Point.Y*factor);Pair(42,v.Bulge);}
                    Pair(97,0);
                }
                Pair(75,0);Pair(76,1);Pair(98,0);
            }
            foreach(var boundary in boundaries)Polyline(region,boundary,true);
        }
        void Write(CadEntity e)
        {
            token.ThrowIfCancellationRequested();if(e.IsErased)return;
            subject=$"the {Describe(e).ToLowerInvariant()} with id {e.Id.Value}";
            switch(e)
            {
                case CadSpline spline:Spline(e,spline.Degree,spline.Knots,spline.Weights,spline.ControlPoints,spline.Closed,spline.Nurbs.IsPeriodic,spline.Nurbs.IsRational);break;
                case CadLine l:Common(e,"LINE");Point(l.Start);Point(l.End,11);break;
                case CadCircle c:Common(e,"CIRCLE");Point(c.Center);Pair(40,c.Radius*factor);break;
                case CadArc a:
                    if(a.IsFullCircle){Common(e,"CIRCLE");Point(a.Center);Pair(40,a.Radius*factor);break;}
                    Common(e,"ARC");Point(a.Center);Pair(40,a.Radius*factor);var start=a.SweepAngleRadians<0?a.StartAngleRadians+a.SweepAngleRadians:a.StartAngleRadians;
                    Pair(100,"AcDbArc");Pair(50,(start*180/Math.PI%360+360)%360);Pair(51,((start+Math.Abs(a.SweepAngleRadians))*180/Math.PI%360+360)%360);break;
                case CadEllipse ellipse:Common(e,"ELLIPSE");WriteEllipseCurve(CadPlanarPrimitive.EllipseArc(ellipse.Center,ellipse.RadiusX,ellipse.RadiusY,ellipse.RotationRadians,0,Math.PI*2),factor,Pair);break;
                case CadEllipseArc arc:Common(e,"ELLIPSE");WriteEllipseCurve(CadPlanarPrimitive.EllipseArc(arc.Center,arc.RadiusX,arc.RadiusY,arc.RotationRadians,arc.StartAngleRadians,arc.SweepAngleRadians),factor,Pair);break;
                case CadRectangle rectangle:Rectangle(rectangle);break;
                case CadPolyline p:Polyline(e,p.Points.Select(p=>(p,0d)).ToArray(),p.Closed);break;
                case CadCompositePath p when p.Segments.All(s=>s is not CadCompositeSplineSegment):
                    var vertices=new List<(CadPointD,double)>();var current=p.StartPoint;
                    foreach(var segment in p.Segments)
                    {
                        if(segment is CadCompositeLineSegment l){vertices.Add((current,0));current=l.End;}
                        else if(segment is CadCompositeArcSegment arc){vertices.Add((current,Math.Tan(arc.SweepAngleRadians/4)));current=CadMatrixD.CreateRotation(arc.SweepAngleRadians,arc.Center).TransformPoint(current);}
                    }
                    if(!p.Closed || !current.NearEquals(p.StartPoint))vertices.Add((current,0));Polyline(e,vertices,p.Closed);break;
                case CadText t:Common(e,"TEXT");Point(t.Position);Pair(40,t.Height*factor);Pair(1,Encode(t.Text));Pair(50,t.RotationRadians*180/Math.PI);Pair(7,"Standard");Pair(100,"AcDbText");break;
                case CadBlockReference b:Common(e,"INSERT");Pair(2,BlockName(doc.GetBlock(b.DefinitionBlockId)));Point(b.Position);Pair(41,b.ScaleX);Pair(42,b.ScaleY);Pair(43,1);Pair(50,b.RotationRadians*180/Math.PI);break;
                case CadDimension d:foreach(var s in d.Strokes){Common(e,"LINE");Point(s.Start);Point(s.End,11);}break;
                case CadRegion region:Region(region);break;
            }
            subject=null;
        }
        Section("BLOCKS");foreach(var block in blocks)
        {
            var paper=block.Kind==CadBlockKind.SystemSpace && block.Id!=BlockId.ModelSpace;var name=BlockName(block);entityOwner=blockHandles[block.Id];subject="block "+name;
            Pair(0,"BLOCK");Pair(5,Handle());Pair(330,entityOwner);Pair(100,"AcDbEntity");if(paper)Pair(67,1);Pair(8,"0");Pair(100,"AcDbBlockBegin");Pair(2,name);Pair(70,IsAnonymousBlock(blockNames[block.Id])?1:0);Point(block.BasePoint);Pair(3,name);Pair(1,"");subject=null;
            if(block.Kind!=CadBlockKind.SystemSpace)foreach(var e in doc.GetEntitiesInBlock(block.Id))Write(e);
            Pair(0,"ENDBLK");Pair(5,Handle());Pair(330,entityOwner);Pair(100,"AcDbEntity");if(paper)Pair(67,1);Pair(8,"0");Pair(100,"AcDbBlockEnd");
        }
        Pair(0,"ENDSEC");Section("ENTITIES");entityOwner=blockHandles[BlockId.ModelSpace];foreach(var e in doc.GetEntitiesInBlock(BlockId.ModelSpace))Write(e);Pair(0,"ENDSEC");
        // Paper space content is reported and omitted, but each space still needs the LAYOUT its block record points to.
        var layoutNames=SymbolNames(spaces.Where(b=>b.Id!=BlockId.ModelSpace).Select(b=>(b.Id,doc.Layouts.Values.FirstOrDefault(l=>l.PaperSpaceBlockId==b.Id)?.Name??"Layout")),false,"Model");layoutNames[BlockId.ModelSpace]="Model";
        Section("OBJECTS");
        Pair(0,"DICTIONARY");Pair(5,rootDictionary);Pair(330,"0");Pair(100,"AcDbDictionary");Pair(281,1);Pair(3,"ACAD_GROUP");Pair(350,groupDictionary);Pair(3,"ACAD_LAYOUT");Pair(350,layoutDictionary);Pair(3,"ACAD_PLOTSTYLENAME");Pair(350,plotStyleDictionary);
        Pair(0,"DICTIONARY");Pair(5,groupDictionary);Pair(330,rootDictionary);Pair(100,"AcDbDictionary");Pair(281,1);
        // AutoCAD rejects an R2000+ layer without a plot style name (group 390).
        Pair(0,"ACDBDICTIONARYWDFLT");Pair(5,plotStyleDictionary);Pair(330,rootDictionary);Pair(100,"AcDbDictionary");Pair(281,1);Pair(3,"Normal");Pair(350,normalPlotStyle);Pair(100,"AcDbDictionaryWithDefault");Pair(340,normalPlotStyle);
        Pair(0,"ACDBPLACEHOLDER");Pair(5,normalPlotStyle);Pair(330,plotStyleDictionary);
        Pair(0,"DICTIONARY");Pair(5,layoutDictionary);Pair(330,rootDictionary);Pair(100,"AcDbDictionary");Pair(281,1);foreach(var space in spaces){Pair(3,Encode(layoutNames[space.Id]));Pair(350,layoutHandles[space.Id]);}
        for(var order=0;order<spaces.Length;order++)
        {
            var space=spaces[order];var model=space.Id==BlockId.ModelSpace;var layout=doc.Layouts.Values.FirstOrDefault(l=>l.PaperSpaceBlockId==space.Id);
            var (width,height)=layout is null?(420d,297d):(layout.PaperWidth,layout.PaperHeight);subject="layout "+layoutNames[space.Id];
            Pair(0,"LAYOUT");Pair(5,layoutHandles[space.Id]);Pair(330,layoutDictionary);
            Pair(100,"AcDbPlotSettings");Pair(1,"");Pair(2,"none_device");Pair(4,"");Pair(6,"");Pair(40,0d);Pair(41,0d);Pair(42,0d);Pair(43,0d);Pair(44,width);Pair(45,height);Pair(46,0d);Pair(47,0d);Pair(48,0d);Pair(49,0d);
            Pair(140,0d);Pair(141,0d);Pair(142,1d);Pair(143,1d);Pair(70,model?1712:688);Pair(72,1);Pair(73,0);Pair(74,model?0:5);Pair(7,"");Pair(75,model?0:16);Pair(76,0);Pair(77,2);Pair(78,300);Pair(147,1d);Pair(148,0d);Pair(149,0d);
            Pair(100,"AcDbLayout");Pair(1,Encode(layoutNames[space.Id]));Pair(70,1);Pair(71,order);Pair(10,0d);Pair(20,0d);Pair(11,width);Pair(21,height);Pair(12,0d);Pair(22,0d);Pair(32,0d);
            Pair(14,1e20);Pair(24,1e20);Pair(34,1e20);Pair(15,-1e20);Pair(25,-1e20);Pair(35,-1e20);Pair(146,0d);Pair(13,0d);Pair(23,0d);Pair(33,0d);Pair(16,1d);Pair(26,0d);Pair(36,0d);Pair(17,0d);Pair(27,1d);Pair(37,0d);Pair(76,0);Pair(330,blockHandles[space.Id]);
        }
        subject=null;Pair(0,"ENDSEC");Pair(0,"EOF");return nextHandle;
    }
    private static StyleId? GraphicStyle(CadEntity e)=>e switch
    {CadSpline v=>v.GraphicStyleId,CadLine v=>v.GraphicStyleId,CadCircle v=>v.GraphicStyleId,CadArc v=>v.GraphicStyleId,CadEllipse v=>v.GraphicStyleId,CadEllipseArc v=>v.GraphicStyleId,CadRectangle v=>v.GraphicStyleId,CadPolyline v=>v.GraphicStyleId,CadCompositePath v=>v.GraphicStyleId,CadText v=>v.GraphicStyleId,CadBlockReference v=>v.GraphicStyleId,CadRegion v=>v.GraphicStyleId,_=>null};
    private static void SetGraphicStyle(CadEntity e,StyleId id)
    {
        switch(e)
        {case CadSpline v:v.SetGraphicStyleInternal(id);break;case CadLine v:v.SetGraphicStyleInternal(id);break;case CadCircle v:v.SetGraphicStyleInternal(id);break;case CadArc v:v.SetGraphicStyleInternal(id);break;case CadEllipse v:v.SetGraphicStyleInternal(id);break;case CadEllipseArc v:v.SetGraphicStyleInternal(id);break;case CadPolyline v:v.SetGraphicStyleInternal(id);break;case CadCompositePath v:v.SetGraphicStyleInternal(id);break;case CadText v:v.SetGraphicStyleInternal(id);break;case CadBlockReference v:v.SetGraphicStyleInternal(id);break;}
    }
}
