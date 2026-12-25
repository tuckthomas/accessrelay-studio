"""Regression cases for the host/package boundary. No installed games are needed."""
import tempfile
import unittest
from pathlib import Path

from check_game_ownership import check


class GameOwnership(unittest.TestCase):
    def scan(self, relative, contents="", published=False):
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp) / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(contents, encoding="utf-8")
            return check(Path(temp), published=published)

    def test_rejects_game_specific_docs_tests_and_linked_sources(self):
        for relative, contents in (
            ("README.md", "NBA 2K27 shot profiles"),
            ("docs/setup.md", "Install nba2k27"),
            (".agents/plans/completed/new-game.md", "Implement NBA 2K27 scripting"),
            ("src/AccessRelayStudio/Core/Timing.cs", "ShotVariant.Rhythm => 510"),
            ("src/AccessRelayStudio/Core/LegacyInputFormat.cs", "new Nba2K27Plugin()"),
            ("src/AccessRelayStudio/Vision/F.cs", 'settings.TryGetProperty("autoOcrTiming", out _)'),
            ("src/AccessRelayStudio/Desktop/A.cs", 'if (gameId == "other-title") return;'),
            ("src/AccessRelayStudio/DesktopUi/src/pages/NewPage.tsx", 'label="Off-Dribble"'),
            ("src/Other/pages/Page.test.tsx", 'name: "NBA 2K27"'),
            ("tools/vision/driver.py", 'print("Verify ball possession before the next action")'),
            ("tools/desktop/Check.cjs", "const profile = { threePointRating: 88 };"),
            ("tools/vision/Verification/Model.cs", 'CameraView = "2K Low"'),
            ("src/New.csproj", r'<Compile Include="..\..\plugins\unrelated\src\Impl.cs"/>'),
            ("src/Engine/Directory.Build.targets", r'<Content Include="$(Sdk)\games\new\main.js"/>'),
            ("src/Engine/Bridge.ts", "import { load } from '../../../AccessRelayMarketplace-Source/plugins/future/plugin'"),
        ):
            with self.subTest(path=relative):
                issues = self.scan(relative, contents)
                self.assertTrue(issues and relative in issues[0], issues)

    def test_rejects_unverified_or_misplaced_audio_models(self):
        for published, folder in [(False, "src/AccessRelayStudio/Audio"), (True, "Assets")]:
            for name in ("DialogueSeparation/mrx.int8.onnx", "SpeakerDetection/segmentation.onnx", "SpeakerDetection/embedding.onnx"):
                issues = self.scan(folder + "/" + name, "different", published)
                self.assertIn("unexpected audio model contents", issues[0])
            for name in ("DialogueSeparation/other.onnx", "SpeakerDetection/other.onnx", "mrx.int8.onnx", "segmentation.onnx"):
                self.assertTrue(self.scan(folder + "/" + name, published=published))

    def test_allows_only_the_exact_sherpa_package_id(self):
        self.assertFalse(self.scan("tools/desktop/Host.csproj", '<PackageReference Include="org.k2fsa.sherpa.onnx" Version="2.0.4" />'))
        self.assertTrue(self.scan("tools/desktop/Host.csproj", '<Content Include="models/org.k2fsa.sherpa.onnx" />'))
        self.assertTrue(self.scan("tools/desktop/Host.csproj", '<Content Include="detector.onnx" />'))

    def test_allows_add_on_names_only_in_versioned_release_notes(self):
        self.assertFalse(self.scan("docs/releases/1.9.0-beta.63.md", "Update NBA 2K27"))
        self.assertTrue(self.scan("docs/releases/installing.md", "Update NBA 2K27"))
        self.assertTrue(self.scan("src/docs/releases/1.9.0.md", "Update NBA 2K27"))

    def test_rejects_any_game_service_implementation(self):
        for service in ("IVisionGamePlugin", "IGamePluginFactory", "IVisionCaptureProfile",
                        "IVisionFeedbackSession", "IGameControllerPlugin", "IReplayPractice",
                        "IVisionLivePredictor", "IVisionClassifiedPredictor", "IVisionPosePredictor",
                        "IVisionCaptureGapTiming", "IVisionRegionTracker"):
            with self.subTest(service=service):
                self.assertTrue(self.scan("src/Linked/Extension.cs",
                                          f"sealed class Arbitrary(int id)\n  : IDisposable, Contracts.{service} {{ }}"))

    def test_rejects_packages_and_new_scripts_even_without_a_known_title(self):
        for name in ("games/unknown/main.ts", "plugins/example/entry.mjs", "packages/other/1.0.0/info.txt",
                     "src/Runtime/GamePacks/anything/data.dat", "src/App/player.lua", "docs/demo/pack.json",
                     "src/App/preset.luac", "src/App/Plugins/another/main.js", "src/App/capture-models/detector.onnx"):
            with self.subTest(name=name):
                self.assertTrue(self.scan(name))

    def test_checks_published_assets_and_bundled_ui(self):
        for name, text in (("App/scripts/action.lua", ""), ("Assets/pack.json", ""),
                           ("bin/Other.Nba2K27.dll", ""), ("DesktopUi/assets/index.js", '"nba2k27"')):
            with self.subTest(name=name):
                self.assertTrue(self.scan(name, text, published=True))

    def test_keeps_shared_contracts_compatibility_and_neutral_tests(self):
        for name, content in (
            ("src/Host/API.cs", "public interface IVisionFeedbackSession { }"),
            ("src/Host/Extension.cs", "public interface IVisionClassifiedPredictor : IVisionLivePredictor { }"),
            ("src/Host/Load.cs", "public class Loader(IGamePluginFactory factory) { }"),
            ("src/AccessRelayStudio/Core/LegacyInputFormat.cs", "public enum ScriptKind { Rhythm, Stepback }"),
            ("src/AccessRelayStudio/WindowsVerification/Fake.cs", "sealed class Fake : IVisionLivePredictor { }"),
            ("src/Host/game-plugins/api.ts", "const selected = training.shotId;"),
            ("src/AccessRelayStudio/Verification/Fixtures/switch-pack/scripts/press.lua", 'output.clear()'),
            ("plugins/accessrelay-studio/plugin.json", "{}"),
            ("docs/marketplace.md", "[Browse](https://github.com/tuckthomas/accessrelay-marketplace)"),
        ):
            with self.subTest(path=name):
                self.assertEqual([], self.scan(name, content))


if __name__ == "__main__":
    unittest.main()
