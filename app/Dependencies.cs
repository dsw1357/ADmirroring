using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Admirroring;

internal static class Dependencies
{
    internal const string AndroidTerms = "https://developer.android.com/tools/releases/platform-tools";
    internal static readonly string[] LocalFiles = { "runtime/scrcpy-server", "flow.dll", "video.dll" };
    internal static readonly string[] AdbFiles = { "runtime/adb.exe", "runtime/AdbWinApi.dll", "runtime/AdbWinUsbApi.dll" };
    internal static readonly string[] FfmpegFiles = { "avcodec-63.dll", "avutil-61.dll", "swresample-7.dll", "swscale-10.dll" };
    private sealed record Package(string Name, string Url, long Size, string Hash, string Prefix, string[] Files, string[] Hashes);
    private static readonly Package Adb = new(
        "Android Platform-Tools 37.0.3",
        "https://dl.google.com/android/repository/platform-tools_r37.0.3-win.zip", 8188601,
        "89D108360A3BF2924D3BEA837239EDACCC22FD6FF5BEFD3787C4348A9FE4F09D",
        "platform-tools/", AdbFiles, new[]{
            "BAE5CE98846B19CAA74A34900850CAA8B21D01976932B2AD83BAEB5DE5651AEE",
            "ED20ABFB8B423029A2278D3947C1A1235774AFD1B0E0E08405591E6F1D237A49",
            "AC658211AC7991CE581F4F2EFFF86358ABDCA8EB1BC0F38D7686CBF4215F7C1F"});
    private static readonly Package Ffmpeg = new(
        "FFmpeg LGPL",
        "https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases/download/autobuild-2026-12-19-13-21/ffmpeg-N-130314-g0fdbea2f63-win64-lgpl-shared.zip", 83201612,
        "5249041BC48CDA53338B3B3E815F57E391597ECB215A4E87B35A4512B2BB5E3B",
        "ffmpeg-N-130314-g0fdbea2f63-win64-lgpl-shared/bin/", FfmpegFiles, new[]{
            "83A42C779BE80A469D85E2EE10DBC8B5FB81DEB30EB98DCFF298B4CC998FDADB",
            "74A622D7CC01791B902F53FA6CCCF416A3D4F021B6BF3411A2EDBF54B8B4E1DA",
            "4C3249B4C81D6747CAD24E17C2EE4678CF298B27EFE69793D86C20683D0FD182",
            "F2038B27D427A3CF4568CC3DF76D6D6994FD8613B79084E63A80578F14714A6A"});
    internal static bool Needs(string root, string[] files) => files.Any(f => !File.Exists(Path.Combine(root,f)));
    internal static async Task InstallAsync(string root, IProgress<string>? progress, CancellationToken ct, HttpClient? transport = null)
    {
        if (Needs(root,LocalFiles)) throw new IOException("앱 자체 파일이 누락되었습니다. GitHub ZIP 전체를 다시 압축 해제하세요.");
        var packages = new[]{Adb,Ffmpeg}.Where(p => Needs(root,p.Files)).ToArray();
        if(packages.Length == 0) return;
        using var owned = transport is null ? new HttpClient{Timeout=TimeSpan.FromMinutes(10)} : null;
        var http = transport ?? owned!;
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        ct=deadline.Token;
        var temp=Path.Combine(root,".dependencies-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            foreach(var package in packages)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report(package.Name+" 다운로드 중…");
                var archive=Path.Combine(temp,package==Adb?"adb.zip":"ffmpeg.zip");
                using(var response=await http.GetAsync(package.Url,HttpCompletionOption.ResponseHeadersRead,ct).ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    if(response.Content.Headers.ContentLength is long len && len != package.Size) throw new IOException("다운로드 크기 불일치: "+package.Name);
                    using var body=await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    using var output=new FileStream(archive,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,true);
                    var buffer=new byte[65536];long total=0;int last=-1;
                    while(true)
                    {
                        int n=await body.ReadAsync(buffer.AsMemory(),ct).ConfigureAwait(false);
                        if(n==0)break;
                        total+=n;if(total>package.Size)throw new IOException("예상 크기를 초과했습니다: "+package.Name);
                        await output.WriteAsync(buffer.AsMemory(0,n),ct).ConfigureAwait(false);
                        int pct=(int)(100*total/package.Size);if(pct/10!=last){last=pct/10;progress?.Report(package.Name+" 다운로드 "+pct+"%");}
                    }
                    if(total!=package.Size)throw new IOException("다운로드가 완료되지 않았습니다: "+package.Name);
                }
                progress?.Report(package.Name+" 무결성 검증 중…");
                Verify(archive,package.Hash);
                using var zip=ZipFile.OpenRead(archive);
                for(int i=0;i<package.Files.Length;i++)
                {
                    var name=Path.GetFileName(package.Files[i]);string path=package.Prefix+name;
                    // Exactly one known entry, never extract the archive as a whole.
                    var entries=zip.Entries.Where(e=>e.FullName==path).ToArray();
                    if(entries.Length!=1 || entries[0].Length>120_000_000)throw new IOException("필수 파일 누락 또는 비정상: "+name);
                    var stage=Path.Combine(temp,name);
                    entries[0].ExtractToFile(stage);
                    Verify(stage,package.Hashes[i]);
                }
            }
            // Verify both packages before touching installed libraries; replace incomplete groups together.
            progress?.Report("필수 구성요소 설치 중…");
            foreach(var package in packages)foreach(var relative in package.Files)
            {
                ct.ThrowIfCancellationRequested();
                var target=Path.Combine(root,relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Move(Path.Combine(temp,Path.GetFileName(relative)),target,true);
            }
            if(Needs(root,AdbFiles)||Needs(root,FfmpegFiles))throw new IOException("필수 구성요소 설치를 완료하지 못했습니다.");
        }
        finally
        {
            // temp is a newly created private directory immediately below the app folder.
            try{Directory.Delete(temp,true);}catch(IOException){}catch(UnauthorizedAccessException){}
        }
    }
    private static void Verify(string file,string expected)
    {
        using var input=File.OpenRead(file);
        if(!Convert.ToHexString(SHA256.HashData(input)).Equals(expected,StringComparison.OrdinalIgnoreCase))
            throw new IOException("SHA-256 불일치: "+Path.GetFileName(file));
    }
}
