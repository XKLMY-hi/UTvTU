from pathlib import Path
import unittest
import yaml
import framework as model


class ExchangeBoundary(unittest.TestCase):
    def setUp(self):
        fixture = Path(__file__).parent / "fixtures" / "melody.ustx"
        self.project = model.import_file(fixture, [])
        self.track = self.project["order"][0]

    def test_clean_ustx_has_valid_neutral_pitch(self):
        report = []
        score = yaml.safe_load(model.export_voice(self.project, self.track, "ustx", report))
        note = score["voice_parts"][0]["notes"][0]
        self.assertTrue(note["pitch"]["snap_first"])
        self.assertEqual([p["y"] for p in note["pitch"]["data"]], [0, 0])
        self.assertEqual(note["vibrato"]["length"], 0)
        self.assertTrue(any(entry["code"] == "projection" for entry in report))

    def test_resolution_requires_explicit_conversion(self):
        self.project["ppq"] = 960
        for fmt in ("ust", "ustx"):
            with self.subTest(fmt=fmt), self.assertRaisesRegex(ValueError, "480 PPQ"):
                model.export_voice(self.project, self.track, fmt, [])

    def test_short_note_cannot_be_silently_lengthened(self):
        source = next(iter(self.project["sources"].values()))
        source["notes"][0]["length"] = 9
        with self.assertRaisesRegex(ValueError, "shorter than 10"):
            model.export_voice(self.project, self.track, "ustx", [])
