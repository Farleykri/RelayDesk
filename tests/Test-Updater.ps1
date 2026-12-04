[CmdletBinding()]
param()
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'Support.ps1')
$project=Split-Path -Parent $PSScriptRoot
$testRoot=New-RelayDeskTestDirectory 'update-client'
$source=Join-Path $testRoot 'UpdateClientFixture.cs'
$binary=Join-Path $testRoot 'UpdateClientFixture.exe'
@'
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Controls;
using RelayDesk;
namespace RelayDesk {
    internal static class AppLock {
        internal static string CaptureAccess(){return "isolated-update-fixture";}
        internal static void EnsureAccess(string access){}
        internal static bool IsLocked {get{return false;}}
    }
    internal static class Platform {
        internal static string DataDirectoryOverride;
        internal static string DataDirectory {get{return DataDirectoryOverride;}}
        internal static string QuoteArgument(string value){return "\""+value+"\"";}
    }
    internal static class ProfileEditor {
        internal static TextBlock Text(string value,double size){return new TextBlock{Text=value,FontSize=size};}
        internal static Button Button(string value,bool primary){return new Button{Content=value};}
    }
}
internal static class UpdateClientFixture {
    private static int checks;
    private static readonly byte[] Desktop=System.Text.Encoding.UTF8.GetBytes("synthetic desktop bytes");
    private static readonly byte[] Mcp=System.Text.Encoding.UTF8.GetBytes("synthetic MCP bytes");
    private static void Assert(bool value,string message){checks++;if(!value)throw new Exception(message);}
    private static void Reject(Action action,string message){bool rejected=false;try{action();}catch(InvalidDataException){rejected=true;}Assert(rejected,message);}
    private static Dictionary<string,object> Release(){
        string root="https://github.com/"+BuildVersion.Repository+"/releases/download/v2.3.0/";
        return new Dictionary<string,object>{{"tag_name","v2.3.0"},{"draft",false},{"prerelease",false},{"assets",new object[]{new Dictionary<string,object>{{"name",UpdateService.PackageName},{"browser_download_url",root+UpdateService.PackageName}},new Dictionary<string,object>{{"name",UpdateService.ManifestName},{"browser_download_url",root+UpdateService.ManifestName}}}}};
    }
    private static string Json(object value){return new JavaScriptSerializer().Serialize(value);}
    private static Dictionary<string,object> Manifest(){return new Dictionary<string,object>{{"schema",1},{"version","2.3.0"},{"asset",UpdateService.PackageName},{"sha256",new string('a',64)},{"files",new Dictionary<string,object>{{"RelayDesk.exe",UpdateService.Hash(Desktop)},{"RelayDesk-mcp.exe",UpdateService.Hash(Mcp)}}}};}
    private static byte[] Zip(params string[] names){
        using(var output=new MemoryStream()){
            using(var zip=new ZipArchive(output,ZipArchiveMode.Create,true))foreach(string name in names){var entry=zip.CreateEntry(name);using(Stream writing=entry.Open()){byte[] bytes=name=="RelayDesk-mcp.exe"?Mcp:Desktop;writing.Write(bytes,0,bytes.Length);}}
            return output.ToArray();
        }
    }
    [STAThread] public static int Main(string[] args){
        Platform.DataDirectoryOverride=args[0];
        var release=UpdateService.ParseRelease(Json(Release()));Assert(release.Version==new Version("2.3.0"),"Stable release parsing failed.");
        foreach(string tag in new[]{"../v2.3.0","v2.3.0/other","v2.3","v2.3.0-beta","v999999999999.1.0"}){var bad=Release();bad["tag_name"]=tag;Reject(()=>UpdateService.ParseRelease(Json(bad)),"Invalid release tag accepted.");}
        foreach(string flag in new[]{"draft","prerelease"}){var bad=Release();bad[flag]=true;Reject(()=>UpdateService.ParseRelease(Json(bad)),"Nonstable release accepted.");}
        var wrong=Release();((Dictionary<string,object>)((object[])wrong["assets"])[0])["browser_download_url"]="https://github.com/unapproved/repository/releases/download/v2.3.0/"+UpdateService.PackageName;Reject(()=>UpdateService.ParseRelease(Json(wrong)),"Another repository supplied the update.");
        var manifest=UpdateService.ParseManifest(Json(Manifest()),release.Version);
        foreach(string field in new[]{"version","asset","sha256"}){var bad=Manifest();bad[field]="invalid";Reject(()=>UpdateService.ParseManifest(Json(bad),release.Version),"Invalid manifest accepted.");}
        var extra=Manifest();((Dictionary<string,object>)extra["files"])["extra.exe"]=new string('b',64);Reject(()=>UpdateService.ParseManifest(Json(extra),release.Version),"Extra binary accepted.");
        foreach(string address in new[]{"http://github.com/file","https://github.com.evil.example/file","https://user@github.com/file","https://github.com:444/file","file:///C:/example","https://127.0.0.1/file","https://github.com/file#fragment"})Reject(()=>UpdateService.ValidateDownloadUri(new Uri(address)),"Unapproved download destination accepted.");
        UpdateService.ValidateDownloadUri(new Uri("https://release-assets.githubusercontent.com/path?temporary=example"));
        string valid=Path.Combine(args[0],"valid");UpdateService.Extract(Zip("RelayDesk.exe","RelayDesk-mcp.exe","README.md","LICENSE"),valid,manifest,CancellationToken.None);
        Assert(File.ReadAllBytes(Path.Combine(valid,"RelayDesk.exe")).SequenceEqual(Desktop),"Desktop bytes changed.");Assert(Directory.GetFiles(valid).Length==2,"Nonbinary files were installed.");
        foreach(string name in new[]{"../RelayDesk.exe","/RelayDesk.exe","payload/RelayDesk.exe","RelayDesk.exe:stream","unexpected.exe","relaydesk.exe"}){string target=Path.Combine(args[0],Guid.NewGuid().ToString("N"));Reject(()=>UpdateService.Extract(Zip(name,"RelayDesk-mcp.exe"),target,manifest,CancellationToken.None),"Unexpected archive name accepted.");}
        Reject(()=>UpdateService.Extract(Zip("RelayDesk.exe","RelayDesk.exe"),Path.Combine(args[0],"duplicate"),manifest,CancellationToken.None),"Duplicate executable accepted.");
        var wrongHash=Manifest();((Dictionary<string,object>)wrongHash["files"])["RelayDesk.exe"]=new string('a',64);var corrupt=UpdateService.ParseManifest(Json(wrongHash),release.Version);Reject(()=>UpdateService.Extract(Zip("RelayDesk.exe","RelayDesk-mcp.exe"),Path.Combine(args[0],"corrupt"),corrupt,CancellationToken.None),"Corrupt binary accepted.");
        using(var cancel=new CancellationTokenSource()){cancel.Cancel();bool aborted=false;try{UpdateService.Extract(Zip("RelayDesk.exe","RelayDesk-mcp.exe"),Path.Combine(args[0],"cancel"),manifest,cancel.Token);}catch(OperationCanceledException){aborted=true;}Assert(aborted,"Cancel ignored.");}
        Assert(UpdatePathSafety.IsCloudPlaceholder(0x9000001A)&&UpdatePathSafety.IsCloudPlaceholder(0x9000F01A),"Cloud placeholder misclassified.");Assert(!UpdatePathSafety.IsCloudPlaceholder(0xA000000C)&&!UpdatePathSafety.IsCloudPlaceholder(0xA0000003),"Symlink/junction classified as cloud file.");
        Console.WriteLine("RelayDesk update client checks passed ("+checks+" assertions; no network or installation).");return 0;
    }
}
'@|Set-Content -LiteralPath $source -Encoding UTF8
$framework=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$wpf=Join-Path $framework 'WPF'
& (Join-Path $framework 'csc.exe') /nologo /codepage:65001 /target:exe /platform:x64 /langversion:5 /warnaserror+ /main:UpdateClientFixture /reference:System.Web.Extensions.dll /reference:System.IO.Compression.dll /reference:System.IO.Compression.FileSystem.dll "/reference:$wpf\WindowsBase.dll" "/reference:$wpf\PresentationCore.dll" "/reference:$wpf\PresentationFramework.dll" "/reference:$framework\System.Xaml.dll" "/out:$binary" (Join-Path $project 'src\Updater.cs') (Join-Path $project 'src\UpdatePathSafety.cs') (Join-Path $project 'src\VersionInfo.cs') $source
if($LASTEXITCODE -ne 0){throw 'Update client fixture compilation failed.'}
& $binary $testRoot
if($LASTEXITCODE -ne 0){throw 'Update client checks failed.'}
Write-Output "Isolated update client test data: $testRoot"
