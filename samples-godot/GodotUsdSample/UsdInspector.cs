using Godot;
using System;
using System.IO;
using System.Linq;
using UsdWasmSharp;

// UsdInspector: プロジェクトに置いた USD ファイルを UsdWasmSharp で開き、
// prim ツリーと属性値を Godot の出力 (GD.Print) に表示する [Tool] スクリプト。
//
// 使い方:
// - このノードを含むシーンを再生すると、_Ready で自動的に読み取る。
// - エディタでシーンを開いたときも読み取る (InspectInEditor が true の間)。
//   エディタ上で読み取り直したいときは、インスペクタで RunInspection を
//   true にする (実行後に false へ戻る)。
// - 読み取るファイルは usd/data/ フォルダに置き、UsdFileName で指定する。
// - WASM モジュール (usd_fullapi.wasm) は prepare.sh で usd/ に配置する。
//   配置されていない場合は、このリポジトリの native/ からも探す。
[Tool]
public partial class UsdInspector : Node
{
    // usd/data/ フォルダ内の USD ファイル名。
    [Export] public string UsdFileName { get; set; } = "scene.usda";

    // エディタでシーンを開いたときにも自動で読み取るかどうか。
    // 初回は WASM モジュールのコンパイルに十数秒かかる (2 回目以降は
    // モジュールキャッシュで高速になる) ので、不要なら false にしておく。
    [Export] public bool InspectInEditor { get; set; } = true;

    private bool _runInspection;

    // インスペクタ上の「ボタン」代わり。true にするとその場で読み取り直す。
    [Export]
    public bool RunInspection
    {
        get => _runInspection;
        set
        {
            _runInspection = value;
            if (value)
            {
                Inspect();
                _runInspection = false;
            }
        }
    }

    public override void _Ready()
    {
        if (Engine.IsEditorHint() && !InspectInEditor)
        {
            GD.Print("[UsdInspector] エディタでは InspectInEditor が off のため読み取りを省略しました。");
            return;
        }

        Inspect();

        // ゲーム実行時は、読み取りが終わったらそのまま終了する
        // (ヘッドレス実行でもプロセスが残らないように)。
        if (!Engine.IsEditorHint())
            GetTree().Quit();
    }

    private void Inspect()
    {
        string projectDir = ProjectSettings.GlobalizePath("res://");
        string dataDir = Path.Combine(projectDir, "usd", "data");

        if (!UsdRuntime.IsInitialized)
        {
            string? wasmPath = ResolveModulePath(projectDir);
            if (wasmPath is null)
            {
                GD.PrintErr(
                    "[UsdInspector] usd_fullapi.wasm が見つかりません。" +
                    "prepare.sh を実行して usd/ に配置してください。");
                return;
            }

            GD.Print($"[UsdInspector] 初期化: {wasmPath}");
            Usd.Initialize(new UsdOptions
            {
                WasmPath = wasmPath,
                DataDirectory = dataDir,
            });
        }

        using var stage = UsdStage.OpenWasi(UsdFileName);
        if (!stage.IsValid())
        {
            GD.PrintErr($"[UsdInspector] ステージを開けませんでした: {UsdFileName}");
            return;
        }

        GD.Print($"[UsdInspector] {UsdFileName} の prim ツリー:");
        int count = 0;
        foreach (UsdPrim prim in stage.TraverseAll())
        {
            using (prim)
            {
                count++;
                string path = prim.GetPath();
                // パスの深さでインデントしてツリーらしく表示する。
                int depth = path.Count(c => c == '/') - 1;
                GD.Print($"{new string(' ', depth * 2)}{path} ({prim.GetTypeName()})");
            }
        }
        GD.Print($"[UsdInspector] prim 数: {count}");

        // 属性も 1 つ読んでみる (型付きラッパーではなく汎用 API の基本形)。
        using var cube = stage.GetPrimAtPath("/World/Cube");
        using var size = cube.GetAttribute("size");
        if (size.Get(out object? value))
            GD.Print($"[UsdInspector] /World/Cube.size = {value}");
    }

    private static string? ResolveModulePath(string projectDir)
    {
        // 1) prepare.sh でコピーされたプロジェクト内のモジュール。
        string inProject = Path.Combine(projectDir, "usd", "usd_fullapi.wasm");
        if (File.Exists(inProject))
            return inProject;

        // 2) このリポジトリのレイアウト
        //    (samples-godot/GodotUsdSample から見た ../../native/)。
        string inRepo = Path.GetFullPath(
            Path.Combine(projectDir, "..", "..", "native", "usd_fullapi.wasm"));
        if (File.Exists(inRepo))
            return inRepo;

        return null;
    }
}
