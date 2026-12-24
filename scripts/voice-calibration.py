#!/usr/bin/env python3
"""Prepares a public speech corpus and scores voice matching (remembered speakers). Run it with python3 -I.

The score decides whether the feature ships. The measuring harnesses (Swift and C#) turn the audio into result
files; this script only reads those, so changing a match limit needs no new run of a harness.

Corpus: the AMI Meeting Corpus, https://groups.inf.ed.ac.uk/ami/corpus/, by the AMI Consortium (University of
Edinburgh and partners), licensed under CC BY 4.0, https://creativecommons.org/licenses/by/4.0/. The copies made
here are resampled and compressed. None of it goes into the repository.

Commands
  fetch [--only MEETING]   Downloads AMI and makes the audio and truth files. Run it again to resume.
  import-own FOLDER...     Copies the system channel and the transcript of the user's calls, three calls at most.
                           Reads ECHODIAR_CONVERSATIONS, or the app's Conversations folder.
  check [--offline]        --offline: the splits, the match rule and the scoring, without the corpus.
                           Otherwise also every audio and truth file of the corpus.
  tune [--splits tune,test]   Works out the match limits from the result files and prints them.
  score --split tune|test|reserve|own   Applies the limits of voice-matching.json. Exit 0 = all criteria hold.
  answer-own NUMBER...|none   Stores the user's answers: the numbers of the wrong lines of the listening list.

Corpus folder C: /Volumes/Thi2TB/EchoDiarQA/voice-calibration, or ECHODIAR_VOICE_CORPUS. The harnesses are written
against this layout. Times are seconds from the start of the audio.
  C/audio/<condition>/<meeting>.caf   16 kHz mono Int16 little-endian. Conditions: clean (headset mix), opus (clean
      through 24 kbit/s Opus), m4a (clean through the app's compression, AAC-LC 32 kbit/s per channel), array (one
      table microphone).
  C/truth/<meeting>.json    [{"participant": "<global participant id>", "start": s, "end": s}]
  C/splits.json             {"tune": [...], "test": [...], "reserve": [...]}, meeting ids
  C/asr/<meeting>.json      Written by the Swift harness, read by both.
  C/results/<stack>/<condition>/<meeting>.json   stack: swift or csharp; condition: the four above and lumped (clean,
      all system segments relabelled s1):
      {"embedder", "harness", "clipLimits", "condition", "meeting", "speakers": {"<label>": {"segments":
      [[start, end], ...], "speechSeconds", "clips": [[start, end], ...], "agreement", "vector": [...] or null,
      "reason": null | "tooLittleSpeech" | "severalVoices" | "noVoice"}}}
      clips: those the clip rule selects, also the ones the embedder then drops. A speaker without a vector is listed
      too, with the reason: tooLittleSpeech = the selected clips already miss the clip limits. When they meet them and
      the ones left after the embedder do not: severalVoices if it dropped any clip for several voices, else noVoice.
  C/own-calls/<folder>/system.caf and transcript.json
  C/own-calls/results/<stack>/<folder>.json      The same result format, condition "own".
  C/own-calls/listening-list.md, answers.json    The list holds real names: only the user reads it.
  C/downloads/              The annotations, and unfinished downloads.

How AMI is scored
  - Who a label is: the participant with the most annotated speech inside the label's segments (a tie goes to the
    first id). A label without any annotated speech is nobody, so any name on it is wrong. A label where that
    participant has under 80 % of the annotated speech is mixed: it counts like the others, and once more on its own.
  - A person is remembered from their best label in a meeting: of the labels that are that person (rule above) and
    have a vector, the one holding most of their annotated speech. When its agreement is under the limit, or no such
    label exists, they are not remembered from that meeting, as in the app. The report counts both cases.
  - Rounds: everybody of the split is remembered from meeting a of their group and the meetings b, c and d are the
    probes, then the same from b, c and d. With three samples: remembered from three meetings, probed with the fourth.
    With one remembered person in the list, all other meetings of the split are probes, also those of the same letter.
  - Trial: one remembered person compared with one speaker of another meeting who is somebody else. Speakers without
    a vector or under the agreement limit are never compared, so they are no trials.
  - Recall: of the labels that meet the clip limits (also when the embedder then gave no vector) and whose person is
    in the list, the share that gets the right name.
  - Lumped: a meeting is refused when its label has no vector or is under the agreement limit. Only refusals for
    several voices count towards the 20 meetings: one for too little speech shows nothing.
"""

import argparse
import array
import contextlib
import copy
import hashlib
import http.client
import io
import json
import math
import os
import re
import shutil
import struct
import subprocess
import sys
import tempfile
import time
import traceback
import urllib.error
import urllib.parse
import urllib.request
import wave
import xml.etree.ElementTree
import zipfile
from pathlib import Path

VOLUME = Path("/Volumes/Thi2TB")
DEFAULT_CORPUS = VOLUME / "EchoDiarQA/voice-calibration"
CONTRACT = Path(__file__).resolve().parent.parent / "windows/tests/EchoDiar.Tests/Fixtures/voice-matching.json"

HOST = "groups.inf.ed.ac.uk"
AUDIO_URL = f"https://{HOST}/ami/AMICorpusMirror/amicorpus/{{0}}/audio/{{0}}.{{1}}.wav"
ANNOTATIONS_URL = f"https://{HOST}/ami/AMICorpusAnnotations/ami_public_manual_1.6.2.zip"
ANNOTATIONS_SHA256 = "b56e5babb2496b8795deeeda7e71178d7fbc9963f94276cf2a3f4b56ebbc9f9d"
MAX_DOWNLOAD = 500_000_000
RETRY_WAITS = (5, 10, 20, 40, 80, 160, 300, 300)

# Scenario groups of four meetings (a-d) and their participants: two groups of each recording site (ES, IS, TS) per
# split. Left out: groups with a missing meeting or array file (IS1002, IS1003, IS1005, IS1007), and those where the
# annotations miss 3 minutes or more at the end of a meeting, or go on after its audio (ES2002, ES2010, TS3003, TS3004,
# TS3007). Diarizers are often trained on AMI's "training" part, so test has the groups outside it first (ES2004,
# ES2014, IS1008, IS1009, TS3006), then reserve (ES2003, ES2011).
SPLITS = {
    "tune": {
        "ES2006": "FEE021 FEE024 FEO023 MEO022",
        "ES2015": "FEE057 FEE058 FEE059 FEE060",
        "IS1000": "FIE081 MIO016 MIO050 MIO082",
        "IS1001": "FIO074 MIO012 MIO020 MIO043",
        "TS3008": "MTD029PM MTD030ID MTD031UID MTD032ME",
        "TS3011": "MTD041PM MTD042ID MTD043UID MTD044ME",
    },
    "test": {
        "ES2004": "FEE013 FEE016 MEE014 MEO015",
        "ES2014": "FEE055 MEE053 MEE054 MEE056",
        "IS1008": "FIE038 FIE073 MIE085 MIO086",
        "IS1009": "FIE088 FIO084 FIO087 FIO089",
        "TS3006": "MTD021PM MTD022ID MTD023UID MTD024ME",
        "TS3009": "MTD033PM MTD034ID MTD035UID MTD036ME",
    },
    "reserve": {
        "ES2003": "MEE009 MEE010 MEE011 MEE012",
        "ES2011": "FEE041 FEE042 FEE043 FEE044",
        "IS1004": "MIE090 MIO019 MIO022 MIO047",
        "IS1006": "FIO041 MIO008 MIO040 MIO078",
        "TS3005": "FTD019UID MTD017PM MTD018ID MTD020ME",
        "TS3012": "MTD045PM MTD046ID MTD047UID MTD048ME",
    },
}
NUMBERS = "abcd"
AUDIO = ("clean", "opus", "m4a", "array")
STACKS = ("swift", "csharp")

# name, audio remembered from, audio probed, samples per person, is the recall a criterion
CONDITIONS = (
    ("clean, one sample", "clean", "clean", 1, True),
    ("opus", "opus", "opus", 1, True),
    ("m4a", "m4a", "m4a", 1, True),
    ("headset to array", "clean", "array", 1, False),
    ("m4a to clean", "m4a", "clean", 1, True),
    ("clean, three samples", "clean", "clean", 3, True),
)
FULL, WITHOUT, ONE = "full list", "full list without them", "one remembered person"

MIN_TRIALS = 1000
MIN_LUMPED = 20
MIN_RECALL = 0.5
SINGLE_VOICE = 0.8
REFUSED_SHARE = 0.1
MARGIN_COST = 0.05


class Problem(Exception):
    """Stops the command with a message. It never holds a name, a title or a folder of the user's calls."""


# MARK: The match rule, as in VoiceMatching.swift


def dot(a, b):
    # Not sum(): Python's compensates rounding errors, the apps' loops do not.
    total = 0.0
    for x, y in zip(a, b):
        total += x * y
    return total


def normalized(vector):
    """None for a zero or non-finite vector, which has no direction."""
    length = math.sqrt(dot(vector, vector))
    if not length > 0 or not math.isfinite(length):
        return None
    return [x / length for x in vector]


def as_floats(vector):
    """The apps keep vectors in single precision."""
    return array.array("f", vector).tolist()


def add(vectors):
    total = vectors[0]
    for vector in vectors[1:]:
        total = [x + y for x, y in zip(total, vector)]
    return total


def combine(clip_vectors):
    """(vector, agreement) of a speaker's clips, or None."""
    clips = [clip for clip in (normalized(as_floats(vector)) for vector in clip_vectors) if clip]
    vector = normalized(add(clips)) if len(clips) >= 2 else None
    if vector is None:
        return None

    def cosine(a, b):
        a, b = normalized(a), normalized(b)
        return dot(a, b) if a and b else 0.0

    agreement = sum(cosine(clip, add(clips[:index] + clips[index + 1:])) for index, clip in enumerate(clips)) / len(clips)
    for second in range(len(clips)):
        for first in range(second):
            sides = [], []
            for clip in clips:
                sides[dot(clip, clips[first]) < dot(clip, clips[second])].append(clip)
            smaller = min(map(len, sides))
            if smaller >= 2 and smaller * 4 >= len(clips):
                agreement = min(agreement, cosine(add(sides[0]), add(sides[1])))
    return as_floats(vector), agreement


def enough_speech(clips, limits):
    total = 0.0
    for start, end in clips:
        total += end - start
    return total >= limits["minTotalSeconds"]


def similarity(a, b):
    """Of two normalized vectors, None = no direction."""
    return dot(a, b) if a and b and len(a) == len(b) else 0.0


def ranking(similarities):
    """[(person, similarity)], the most alike first; ties keep the order of the list."""
    return sorted(similarities, key=lambda pair: -pair[1])


def decide(similarities, agreement, limits):
    """The person this speaker is, or None, from [(person, similarity of their best sample)]."""
    ranked = ranking(similarities)
    if agreement < limits["agreement"] or not ranked or not ranked[0][1] >= limits["similarity"]:
        return None
    if len(ranked) > 1 and ranked[0][1] - ranked[1][1] < limits["margin"]:
        return None
    return ranked[0][0]


# MARK: Files


def corpus_folder(create=False):
    override = os.environ.get("ECHODIAR_VOICE_CORPUS")
    corpus = Path(override) if override else DEFAULT_CORPUS
    if not override and not os.path.ismount(VOLUME):
        raise Problem(f"{VOLUME} is not mounted")
    if create:
        corpus.mkdir(parents=True, exist_ok=True)
    if not corpus.is_dir():
        raise Problem(f"no corpus at {corpus}: run fetch first")
    return corpus


def read_json(path, where):
    try:
        return json.loads(Path(path).read_text(encoding="utf-8"))
    except FileNotFoundError:
        raise Problem(f"{where}: missing") from None
    except (ValueError, OSError):
        raise Problem(f"{where}: unreadable") from None


def write_text(path, text):
    path.parent.mkdir(parents=True, exist_ok=True)
    partial = path.with_name(path.name + ".partial")
    partial.write_text(text, encoding="utf-8")
    os.replace(partial, path)


def write_json(path, value):
    write_text(path, json.dumps(value, indent=1) + "\n")


def meetings_of(split):
    return [group + number for group in SPLITS[split] for number in NUMBERS]


def split_lists():
    return {split: meetings_of(split) for split in SPLITS}


def caf_seconds(path):
    """The length of a CAF in the one format the harnesses read."""
    with open(path, "rb") as file:
        if file.read(8) != b"caff\x00\x01\x00\x00":
            raise ValueError("not a CAF")
        described = False
        while len(header := file.read(12)) == 12:
            kind, size = struct.unpack(">4sq", header)
            if kind == b"desc":
                rate, codec, flags, packet, frames, channels, bits = struct.unpack(">d4sIIIII", file.read(32))
                # Flags: bit 0 = float, bit 1 = little-endian.
                if (rate, codec, flags, packet, frames, channels, bits) != (16000, b"lpcm", 2, 2, 1, 1, 16):
                    raise ValueError("not 16 kHz mono Int16 little-endian")
                described = True
                size -= 32
            elif kind == b"data":
                left = os.fstat(file.fileno()).st_size - file.tell()
                if not described or not 4 < size <= left:
                    raise ValueError("cut off")
                return (size - 4) / 2 / 16000  # 4 bytes of edit count
            if size < 0:
                raise ValueError("bad chunk")
            file.seek(size, os.SEEK_CUR)
    raise ValueError("no audio data")


def ffmpeg(*arguments):
    # Its messages can hold a title or a folder name, so they are not passed on.
    command = ["ffmpeg", "-nostdin", "-v", "error", "-y", "-protocol_whitelist", "file", *map(str, arguments)]
    if subprocess.run(command, stdin=subprocess.DEVNULL, capture_output=True).returncode != 0:
        raise Problem("ffmpeg failed")


def make_caf(source, target, seconds=None, tolerance=0.1, input_options=(), filters=()):
    """Decodes `source` to the harness format; `seconds` is the length it must have."""
    target.parent.mkdir(parents=True, exist_ok=True)
    partial = target.with_name(target.name + ".partial")
    ffmpeg(*input_options, "-i", source, "-map", "0:a:0", *filters, "-map_metadata", "-1", "-ar", 16000, "-ac", 1,
           "-c:a", "pcm_s16le", "-f", "caf", partial)
    length = caf_seconds(partial)
    if seconds is not None and abs(length - seconds) > tolerance:
        partial.unlink()
        raise Problem(f"{target.parent.name}/{target.name}: {length:.2f} s instead of {seconds:.2f} s")
    os.replace(partial, target)


# MARK: fetch


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *_):
        return None  # A redirect could leave the host; it becomes an HTTP error.


def download(url, target):
    """Downloads with growing waits, going on where the last try stopped."""
    address = urllib.parse.urlsplit(url)
    if address.scheme != "https" or address.hostname != HOST:
        raise Problem("refusing to download from another host")
    target.parent.mkdir(parents=True, exist_ok=True)
    partial = target.with_name(target.name + ".part")
    for wait in (*RETRY_WAITS, None):
        try:
            download_rest(url, partial)
            os.replace(partial, target)
            return
        except (OSError, http.client.HTTPException, ValueError) as error:
            code = getattr(error, "code", None)
            if wait is None or code in (301, 302, 303, 307, 308, 401, 403, 404):
                raise Problem(f"download failed ({code or type(error).__name__}): {url}") from None
            print(f"  {code or type(error).__name__}, next try in {wait} s", flush=True)
            time.sleep(wait)


def download_rest(url, partial):
    have = partial.stat().st_size if partial.exists() else 0
    request = urllib.request.Request(url, headers={"Range": f"bytes={have}-"} if have else {})
    try:
        response = urllib.request.build_opener(NoRedirect).open(request, timeout=60)
    except urllib.error.HTTPError as error:
        if error.code == 416:  # The kept part is as long as the file or longer: start over.
            partial.unlink()
        raise
    with response:
        if response.status == 206:
            given = re.fullmatch(r"bytes (\d+)-\d+/(\d+)", response.headers["Content-Range"] or "")
            if not given or int(given[1]) != have:
                raise ValueError("another range")
            total = int(given[2])
        else:
            have, total = 0, int(response.headers["Content-Length"] or 0)
        if not 0 < total <= MAX_DOWNLOAD:
            raise ValueError("unexpected size")
        with open(partial, "ab" if have else "wb") as file:
            while have < total and (chunk := response.read(min(1 << 20, total - have))):
                file.write(chunk)
                have += len(chunk)
    if have != total:
        raise ValueError("cut off")


def parse_xml(data):
    # No entities: they need a DOCTYPE. A NUL byte means UTF-16, where the search would miss it.
    if b"<!DOCTYPE" in data or b"<!ENTITY" in data or b"\0" in data:
        raise Problem("annotations: refusing XML with a DOCTYPE")
    return xml.etree.ElementTree.fromstring(data)


def annotations(corpus):
    """The annotation archive, downloaded once. Its members are read in memory, never extracted."""
    path = corpus / "downloads" / "ami_public_manual_1.6.2.zip"
    if not path.exists():
        print("annotations (23 MB)", flush=True)
        download(ANNOTATIONS_URL, path)
    if hashlib.sha256(path.read_bytes()).hexdigest() != ANNOTATIONS_SHA256:
        path.unlink()
        raise Problem("annotations: not the expected file, run fetch again")
    archive = zipfile.ZipFile(path)
    for name in archive.namelist():
        if name.startswith(("/", "\\")) or ".." in re.split(r"[/\\]", name):
            raise Problem("annotations: a path leaves the archive")
    return archive


def member(archive, name):
    try:
        if archive.getinfo(name).file_size > 50_000_000:
            raise Problem(f"annotations: {name} is too large")
        return parse_xml(archive.read(name))
    except KeyError:
        raise Problem(f"annotations: no {name}") from None


def participants_by_meeting(archive):
    """{meeting: {letter: global participant id}}. The letters are seats: people change them between meetings."""
    return {
        meeting.get("observation"): {s.get("nxt_agent"): s.get("global_name") for s in meeting.findall("speaker")}
        for meeting in member(archive, "corpusResources/meetings.xml").findall("meeting")
    }


def truth_of(archive, meeting, seats):
    turns = []
    for letter, participant in seats.items():
        for segment in member(archive, f"segments/{meeting}.{letter}.segments.xml").iter("segment"):
            start, end = float(segment.get("transcriber_start")), float(segment.get("transcriber_end"))
            if end > start:
                turns.append({"participant": participant, "start": start, "end": end})
    return sorted(turns, key=lambda turn: (turn["start"], turn["end"], turn["participant"]))


def fetch(only):
    corpus = corpus_folder(create=True)
    archive = annotations(corpus)
    seats = participants_by_meeting(archive)
    for groups in SPLITS.values():
        for group, people in groups.items():
            if any(set(seats[group + number].values()) != set(people.split()) for number in NUMBERS):
                raise Problem(f"{group}: the participants differ from the corpus metadata")
    if only and only not in seats:
        raise Problem("--only: no such meeting")
    write_json(corpus / "splits.json", split_lists())
    meetings = [only] if only else [meeting for split in SPLITS for meeting in meetings_of(split)]
    for index, meeting in enumerate(meetings, 1):
        print(f"{index}/{len(meetings)} {meeting}", flush=True)
        write_json(corpus / "truth" / f"{meeting}.json", truth_of(archive, meeting, seats[meeting]))
        fetch_audio(corpus, meeting)


def usable(path):
    try:
        return caf_seconds(path) > 0
    except (OSError, ValueError, struct.error):
        return False


def fetch_audio(corpus, meeting):
    files = {condition: corpus / "audio" / condition / f"{meeting}.caf" for condition in AUDIO}
    # Clean first: the others are made from it or compared with it.
    for condition, microphone in (("clean", "Mix-Headset"), ("array", "Array1-01")):
        if usable(files[condition]):
            continue
        raw = corpus / "downloads" / f"{meeting}.{microphone}.wav"
        download(AUDIO_URL.format(meeting, microphone), raw)
        try:
            with wave.open(str(raw)) as file:
                seconds = file.getnframes() / file.getframerate()
        except (wave.Error, EOFError):
            raw.unlink()
            raise Problem(f"{raw.name}: not a WAV file, run fetch again") from None
        make_caf(raw, files[condition], seconds, input_options=("-f", "wav"))
        raw.unlink()
    seconds = caf_seconds(files["clean"])
    # The app's compressor: AudioToolbox AAC-LC at 16 kHz with a constant 32 kbit/s per channel (AudioCompressor.swift).
    encoders = {
        "opus": (".ogg", ("-c:a", "libopus", "-application", "voip", "-b:a", "24k")),
        "m4a": (".m4a", ("-c:a", "aac_at", "-aac_at_mode", "cbr", "-b:a", "32k")),
    }
    for condition, (suffix, options) in encoders.items():
        if usable(files[condition]):
            continue
        # Both containers store the codec's delay, and ffmpeg cuts it off again when decoding.
        encoded = corpus / "downloads" / f"{meeting}{suffix}"
        ffmpeg("-i", files["clean"], *options, encoded)
        make_caf(encoded, files[condition], seconds)
        encoded.unlink()


# MARK: import-own


def own_calls(corpus):
    """The imported calls, the earliest first (their names start with the date)."""
    root = corpus / "own-calls"
    if not root.is_dir():
        return []
    return sorted(p for p in root.iterdir() if p.is_dir() and p.name != "results" and not p.name.startswith("."))


def import_own(names):
    corpus = corpus_folder(create=True)
    source = Path(os.environ.get("ECHODIAR_CONVERSATIONS")
                  or Path.home() / "Library/Application Support/EchoDiar/Conversations")
    names = list(dict.fromkeys(names))
    present = {call.name for call in own_calls(corpus)}
    if len(present | set(names)) > 3:
        raise Problem("the user allowed three calls at most, the ones already imported included")
    for index, name in enumerate(names, 1):
        where = f"call {index} of {len(names)}"
        if name in present:
            print(f"{where}: already imported")
            continue
        if not re.fullmatch(r"[A-Za-z0-9_][A-Za-z0-9_.-]*", name) or name == "results":
            raise Problem(f"{where}: not a conversation folder name")
        folder = source / name
        if folder.is_symlink() or not folder.is_dir():
            raise Problem(f"{where}: no such conversation")
        import_call(folder, corpus / "own-calls", where)
        print(f"{where}: imported")


def import_call(folder, target, where):
    transcript = folder / "transcript.json"
    if transcript.is_symlink() or not system_labels(read_json(transcript, f"{where}: transcript")):
        raise Problem(f"{where}: the transcript has no speaker of the system channel")
    # The user's own voice is on channel 0; a mono mix would put it into everybody's clips.
    system = folder / "audio-system.m4a"
    stereo = next((folder / n for n in ("audio.m4a", "audio.caf") if (folder / n).is_file()), None)
    audio, channels = (system, 1) if system.is_file() else (stereo, 2)
    if audio is None or audio.is_symlink():
        raise Problem(f"{where}: no audio")
    probe = subprocess.run(
        ["ffprobe", "-v", "error", "-protocol_whitelist", "file", "-select_streams", "a:0", "-show_entries",
         "stream=channels,duration", "-of", "json", str(audio)], stdin=subprocess.DEVNULL, capture_output=True, text=True)
    stream = (json.loads(probe.stdout or "{}").get("streams") or [{}])[0]
    if probe.returncode != 0 or stream.get("channels") != channels:
        raise Problem(f"{where}: the audio has no separate system channel")
    target.mkdir(parents=True, exist_ok=True)
    partial = Path(tempfile.mkdtemp(prefix=".partial-", dir=target))
    try:
        length = float(stream["duration"]) if "duration" in stream else None
        make_caf(audio, partial / "system.caf", length, tolerance=1,
                 filters=("-af", "pan=mono|c0=c1") if channels == 2 else ())
        shutil.copyfile(transcript, partial / "transcript.json")
        os.replace(partial, target / folder.name)
    finally:
        shutil.rmtree(partial, ignore_errors=True)


def label_order(label):
    """s2 before s10."""
    return (int(label[1:]), label) if re.fullmatch(r"s\d+", label) else (sys.maxsize, label)


def system_labels(transcript):
    labels = {s.get("speaker") for s in transcript.get("segments") or [] if s.get("channel") == "system"}
    return sorted((label for label in labels if isinstance(label, str)), key=label_order)


def named_people(transcript):
    """[(name, its labels)] of the system speakers. The place in the list is the P number, the same in every run."""
    names = transcript.get("speakerNames") or {}
    people = {}
    for label in system_labels(transcript):
        name = " ".join((names.get(label) or "").split())
        if name:
            people.setdefault(name.casefold(), (name, []))[1].append(label)
    return list(people.values())


# MARK: Result files


def load_contract():
    return read_json(CONTRACT, "voice-matching.json")


def match_limits(contract, embedder):
    limits = contract["matchLimits"].get(embedder)
    if limits is None:
        raise Problem(f"voice-matching.json has no match limits for {embedder}")
    if any(not math.isfinite(limits[key]) for key in ("similarity", "margin", "agreement")) or limits["margin"] <= 0:
        raise Problem(f"voice-matching.json: the limits of {embedder} must be numbers, with a margin above 0")
    return limits


def one_origin(corpus, stack, contract):
    """The embedder id of a stack, after checking that all its files come from the same embedder and harness."""
    paths = sorted((corpus / "results" / stack).glob("*/*.json"))
    own = sorted((corpus / "own-calls" / "results" / stack).glob("*.json"))
    origins = {}
    for path in paths + own:
        where = f"{stack}: a result of an own call" if path in own else str(path.relative_to(corpus))
        result = read_json(path, where)
        if not result.get("embedder") or result.get("harness") is None:
            raise Problem(f"{where}: no embedder or harness")
        if result.get("clipLimits") != contract["clipLimits"]:
            raise Problem(f"{where}: other clipLimits than voice-matching.json, run the harness again")
        origins.setdefault((result["embedder"], result["harness"]), where)
    if not origins:
        raise Problem(f"{stack}: results missing")
    if len(origins) > 1:
        examples = "; ".join(f"{name}, harness {harness}: {where}" for (name, harness), where in origins.items())
        raise Problem(f"{stack}: results of different embedders or harnesses ({examples})")
    return next(iter(origins))[0]


def intervals(value, where):
    for pair in value:
        if len(pair) != 2 or not all(math.isfinite(x) for x in pair) or pair[1] < pair[0]:
            raise Problem(f"{where}: bad times")
    return value


def read_labels(path, where, condition, meeting, contract):
    """The speakers of one result file: [{"label", "segments", "clips", "speech", "vector", "agreement", ...}]."""
    result = read_json(path, where)
    if (result.get("condition"), result.get("meeting")) != (condition, meeting):
        raise Problem(f"{where}: made for another condition or meeting")
    labels = []
    for label, speaker in sorted(result["speakers"].items(), key=lambda item: label_order(item[0])):
        vector, agreement = speaker["vector"], speaker["agreement"]
        if (vector is None) != (speaker["reason"] is not None):
            raise Problem(f"{where}: a speaker needs a vector or a reason, and not both")
        if vector is not None:
            vector = normalized(as_floats(vector))
            if vector is None or agreement is None or not math.isfinite(agreement):
                raise Problem(f"{where}: an unusable vector or agreement")
        clips = intervals(speaker["clips"], where)
        labels.append({
            "label": label, "meeting": meeting, "vector": vector, "agreement": agreement, "reason": speaker["reason"],
            "segments": intervals(speaker["segments"], where), "clips": clips, "speech": speaker["speechSeconds"],
            # A label the embedder gave up on still had enough speech: a miss, not an excuse.
            "enough": vector is not None or enough_speech(clips, contract["clipLimits"]),
            "similar": {},
        })
    return labels


def merged(pairs):
    result = []
    for start, end in sorted(pairs):
        if result and start <= result[-1][1]:
            result[-1][1] = max(result[-1][1], end)
        else:
            result.append([start, end])
    return result


def overlap(first, second):
    """Seconds two merged lists have in common."""
    total, i, j = 0.0, 0, 0
    while i < len(first) and j < len(second):
        total += max(0.0, min(first[i][1], second[j][1]) - max(first[i][0], second[j][0]))
        if first[i][1] < second[j][1]:
            i += 1
        else:
            j += 1
    return total


def read_truth(corpus, meeting):
    turns = {}
    for turn in read_json(corpus / "truth" / f"{meeting}.json", f"truth/{meeting}.json"):
        turns.setdefault(turn["participant"], []).append((turn["start"], turn["end"]))
    return {participant: merged(pairs) for participant, pairs in sorted(turns.items())}


def main_speaker(pairs, truth):
    """(who, their seconds, their share of the annotated speech) inside these times; who is None for no speech."""
    pairs = merged(pairs)
    seconds = {participant: overlap(pairs, turns) for participant, turns in truth.items()}
    total = math.fsum(seconds.values())
    if not total > 0:
        return None, 0.0, 0.0
    who = max(seconds, key=seconds.get)
    return who, seconds[who], seconds[who] / total


def load_split(corpus, stack, split, contract):
    """{condition: {meeting: labels}}, each label with who it is. Fails with the list of everything that is missing."""
    data, missing = {}, []
    truths = {meeting: read_truth(corpus, meeting) for meeting in meetings_of(split)}
    sizes = set()
    for condition in (*AUDIO, "lumped"):
        data[condition] = {}
        for meeting in meetings_of(split):
            where = f"results/{stack}/{condition}/{meeting}.json"
            if not (corpus / where).is_file():
                missing.append(where)
                continue
            labels = read_labels(corpus / where, where, condition, meeting, contract)
            if condition == "lumped" and len(labels) != 1:
                raise Problem(f"{where}: must hold exactly one speaker")
            for label in labels:
                label["who"], label["seconds"], label["share"] = main_speaker(label["segments"], truths[meeting])
                if label["vector"]:
                    sizes.add(len(label["vector"]))
            if condition == "lumped":
                clip_owners = {main_speaker([clip], truths[meeting])[0] for clip in labels[0]["clips"]}
                labels[0]["clip people"] = len(clip_owners - {None})
            data[condition][meeting] = labels
    if missing:
        raise Problem(f"{len(missing)} result files missing, among them " + ", ".join(missing[:3]))
    if len(sizes) > 1:
        raise Problem(f"{stack}: vectors of different lengths")
    return data


# MARK: Trials


def comparable(label, limits):
    """False for a speaker that is neither remembered nor matched."""
    return label["vector"] is not None and not label["agreement"] < limits["agreement"]


def remember(data, groups, condition, number, limits):
    """The list of one round, and how many people could not be remembered as they should.

    Each person: (participant, the meetings they are remembered from, their samples)."""
    _, audio, _, samples, _ = condition
    numbers = [number] if samples == 1 else [n for n in NUMBERS if n != number]
    people, counts = [], {"wanted": 0, "no label of their own": 0, "refused": 0}
    for group, members in groups.items():
        homes = [group + n for n in numbers]
        for person in members.split():
            chosen = []
            for home in homes:
                counts["wanted"] += 1
                own = [label for label in data[audio][home] if label["who"] == person and label["vector"]]
                best = max(own, key=lambda label: label["seconds"], default=None)
                if best is None:
                    counts["no label of their own"] += 1
                elif not comparable(best, limits):
                    counts["refused"] += 1
                else:
                    chosen.append(best)
            if chosen:
                people.append((person, homes, chosen))
    return people, counts


def probes_of(data, groups, condition, limits):
    """All probes of all rounds of one condition: [{"label", "full", "similar": [(person, similarity)]}].

    `similar` leaves out the people remembered from the probe's own meeting, so no one is compared with the recording
    they were remembered from. full = the probe also counts with everybody in the list, which needs a meeting that
    nobody was remembered from. The similarity is None for a speaker that is not compared."""
    _, _, audio, samples, _ = condition
    probes, totals = [], {}
    for number in NUMBERS:
        people, counts = remember(data, groups, condition, number, limits)
        for key, count in counts.items():
            totals[key] = totals.get(key, 0) + count
        for group in groups:
            for n in NUMBERS:
                meeting = group + n
                for label in data[audio][meeting]:
                    similar = [
                        (person, best_similarity(label, chosen) if comparable(label, limits) else None)
                        for person, homes, chosen in people if meeting not in homes
                    ]
                    full = (n != number) if samples == 1 else (n == number)
                    probes.append({"label": label, "full": full, "similar": similar})
    return probes, totals


def best_similarity(label, samples):
    best = None
    for sample in samples:
        key = id(sample)  # Labels live as long as the data, so an id is never reused.
        if key not in label["similar"]:
            label["similar"][key] = similarity(label["vector"], sample["vector"])
        if best is None or label["similar"][key] > best:
            best = label["similar"][key]
    return best


def tally(probes, limits):
    """{list: {"trials", "wrong", "returning", "right"}} and the wrong names, for the three kinds of list."""
    counts = {kind: {"trials": 0, "wrong": 0, "returning": 0, "right": 0} for kind in (FULL, WITHOUT, ONE)}
    wrong_names = []

    def judge(kind, label, similar):
        count, who = counts[kind], label["who"]
        returning = label["enough"] and any(person == who for person, _ in similar)
        count["returning"] += returning
        if not comparable(label, limits):
            return
        count["trials"] += len([person for person, _ in similar if person != who])
        name = decide(similar, label["agreement"], limits)
        if name is not None and name == who:
            count["right"] += 1
        elif name is not None:
            count["wrong"] += 1
            wrong_names.append(f"{kind}: {label['meeting']} {label['label']} is {who or 'nobody'}, named {name}")

    for probe in probes:
        label, similar = probe["label"], probe["similar"]
        if probe["full"]:
            judge(FULL, label, similar)
            judge(WITHOUT, label, [pair for pair in similar if pair[0] != label["who"]])
        for pair in similar:
            judge(ONE, label, [pair])
    return counts, wrong_names


# MARK: score


def enough_recall(count):
    return count["returning"] > 0 and count["right"] >= MIN_RECALL * count["returning"]


def evaluate(data, groups, limits):
    """Prints the table of one embedder and returns the reasons it fails, each starting with its criterion."""
    failures = []
    print(f"  {'condition':<22}{'list':<25}{'trials':>7}{'wrong':>7}{'recall':>18}")

    def row(name, kind, count, recall, reasons, note=""):
        print(f"  {name:<22}{kind:<25}{count['trials']:>7}{count['wrong']:>7}{recall:>18}  "
              + (f"FAIL ({', '.join(reasons)})" if reasons else "pass") + note)
        failures.extend(f"{reason}: {name}, {kind}" for reason in reasons)

    details = []
    for condition in CONDITIONS:
        name, *_, recall_counts = condition
        probes, totals = probes_of(data, groups, condition, limits)
        counts, wrong_names = tally(probes, limits)
        for kind, count in counts.items():
            reasons = []
            if count["trials"] < MIN_TRIALS:
                reasons.append("too few trials")
            if count["wrong"]:
                reasons.append("wrong names")
            if recall_counts and kind != WITHOUT and not enough_recall(count):
                reasons.append("recall")
            note = "" if recall_counts or kind == WITHOUT else " (recall is only reported)"
            row(name, kind, count, "-" if kind == WITHOUT else share(count["right"], count["returning"]), reasons, note)
        wanted, lost, refused = totals["wanted"], totals["no label of their own"], totals["refused"]
        details.append(f"  {name}: remembered {wanted - lost - refused} of {wanted} samples ({lost} without a label of "
                       f"their own, {refused} refused as several voices)")
        mixed = [probe for probe in probes if probe["label"]["share"] < SINGLE_VOICE]
        mixed_counts, _ = tally(mixed, limits)
        details.append("    mixed labels: " + "; ".join(
            f"{kind}: {count['right']} right, {count['wrong']} wrong" for kind, count in mixed_counts.items())
            + f" ({len({id(probe['label']) for probe in mixed})} labels)")
        details += [f"    wrong: {line}" for line in wrong_names[:5]]
        if len(wrong_names) > 5:
            details.append(f"    and {len(wrong_names) - 5} more wrong names")

    proof, accepted = 0, []
    for meeting, (label,) in data["lumped"].items():
        if label["vector"] is None:
            outcome = f"refused ({label['reason']})"
            proof += label["reason"] == "severalVoices"
        else:
            refused = not comparable(label, limits)
            outcome = f"{'refused' if refused else 'ACCEPTED'} (agreement {label['agreement']:.3f})"
            proof += 1
            if not refused:
                accepted.append(meeting)
        details.append(f"  lumped {meeting}: {outcome}, its clips hold {label['clip people']} people")
    reasons = (["lumped accepted"] if accepted else []) + (["too few lumped meetings"] if proof < MIN_LUMPED else [])
    print(f"  {'lumped':<22}{'':<25}{proof:>7}{'':>7}{'':>18}  "
          + (f"FAIL ({', '.join(reasons)})" if reasons else "pass")
          + f" ({len(accepted)} of {len(data['lumped'])} meetings accepted)")
    failures.extend(f"{reason}: lumped" for reason in reasons)
    print("\n".join(details))
    return failures


def share(part, whole):
    return f"{part}/{whole} = {100 * part / whole:.0f} %" if whole else "0/0"


def check_splits_file(corpus):
    if read_json(corpus / "splits.json", "splits.json") != split_lists():
        raise Problem("splits.json differs from the splits of this script")


def score_corpus(corpus, contract, split, stacks=STACKS):
    check_splits_file(corpus)
    failures = []
    for stack in stacks:
        embedder = one_origin(corpus, stack, contract)
        limits = match_limits(contract, embedder)
        data = load_split(corpus, stack, split, contract)
        print(f"{stack}: {embedder}, split {split}, similarity {limits['similarity']}, margin {limits['margin']}, "
              f"agreement {limits['agreement']}")
        failures += [f"{stack}: {failure}" for failure in evaluate(data, SPLITS[split], limits)]
    print("PASS" if not failures else "FAIL\n  " + "\n  ".join(failures))
    return failures


# MARK: tune


def value_refusing(values, part):
    """The highest limit that refuses at most `part` of the values (a value equal to the limit passes)."""
    return sorted(values)[int(len(values) * part)]


def value_reached(values, total):
    """The highest limit that enough of `total` labels still reach for the recall criterion, or None."""
    needed = math.ceil(total * MIN_RECALL)
    return sorted(values, reverse=True)[needed - 1] if 0 < needed <= len(values) else None


def halfway(low, high):
    """A short number halfway, or None when the two ends are the wrong way round."""
    if low is None or high is None or not low < high:
        return None
    middle = (low + high) / 2
    return next((r for digits in range(4, 17) if low < (r := round(middle, digits)) < high), None)


def propose(datasets):
    """Prints how the limits of one embedder follow from the results, and returns them, or None when it fails.

    `datasets` is [(data, groups)], one per split. Each split has its own lists and must meet the recall criterion on
    its own; everything else is taken together."""

    def every(condition, limits):
        return [probes_of(data, groups, condition, limits)[0] for data, groups in datasets]

    def fails(reason):
        print(f"  This embedder FAILS: {reason}")

    lumped = [(labels[0]["agreement"], meeting) for data, _ in datasets
              for meeting, labels in data["lumped"].items() if labels[0]["vector"]]
    # The array is left out here, as its recall is no criterion.
    single = [label["agreement"] for data, _ in datasets for audio in ("clean", "opus", "m4a")
              for labels in data[audio].values() for label in labels
              if label["vector"] and label["share"] >= SINGLE_VOICE]
    if not single:
        return fails("no single-voice label has a vector")
    tenth = value_refusing(single, REFUSED_SHARE)
    print(f"  agreement: tenth percentile of {len(single)} single-voice labels {tenth:.4f}")
    if lumped:
        print(f"  agreement: most alike of {len(lumped)} lumped meetings {max(lumped)[0]:.4f} ({max(lumped)[1]})")
        agreement = halfway(max(lumped)[0], tenth)
    else:
        print("  agreement: no lumped meeting has a vector, so the tenth percentile itself is the limit")
        agreement = tenth
    if agreement is None:
        return fails("a lumped meeting is as alike as a tenth of the single-voice labels")
    limits = {"similarity": -1.0, "margin": 0.0, "agreement": agreement}

    highest_wrong, reached = None, []
    for condition in CONDITIONS:
        for probes in every(condition, limits):
            wrong = max((s for p in probes if comparable(p["label"], limits)
                         for person, s in p["similar"] if person != p["label"]["who"]), default=None)
            returning = [s for p in probes if p["label"]["enough"]
                         for person, s in p["similar"] if person == p["label"]["who"]]
            limit = value_reached([s for s in returning if s is not None], len(returning))
            print(f"  similarity, {condition[0]}: highest wrong {shown(wrong)}, half of {len(returning)} returning "
                  f"speakers reach {shown(limit)}" + ("" if condition[4] else " (only reported)"))
            if wrong is not None:
                highest_wrong = wrong if highest_wrong is None else max(highest_wrong, wrong)
            if condition[4]:
                reached.append(limit)
    if None in reached:
        return fails("too few returning speakers are left for the recall criterion")
    if highest_wrong is None:
        return fails("nobody was compared with somebody else")
    limits["similarity"] = halfway(highest_wrong, min(reached))
    print(f"  similarity: highest wrong {highest_wrong:.4f}, the recall criterion would just be met at "
          f"{min(reached):.4f}")
    if limits["similarity"] is None:
        return fails("a wrong person is as alike as the recall criterion allows")

    leads, bounds = [], []
    for condition in CONDITIONS:
        for probes in every(condition, limits):
            lead, returning = [], 0
            for probe in probes:
                label, similar = probe["label"], probe["similar"]
                if not probe["full"] or not any(person == label["who"] for person, _ in similar):
                    continue
                returning += label["enough"]
                if comparable(label, limits) and decide(similar, label["agreement"], limits) == label["who"]:
                    ranked = ranking(similar)
                    lead.append(ranked[0][1] - ranked[1][1] if len(ranked) > 1 else math.inf)
            leads += lead
            if condition[4]:
                bounds.append(value_reached(lead, returning))
    if None in bounds:
        return fails("the recall criterion is not met with the full list, whatever the margin")
    cheap = value_refusing(leads, MARGIN_COST)
    print(f"  margin: {len(leads)} correct names with the full list, at most 5 % lost up to {cheap:.4f}, "
          f"the recall criterion met up to {min(bounds):.4f}")
    highest = min(cheap, *bounds, 1.0)
    limits["margin"] = round(highest, 4)
    if limits["margin"] > highest:  # Rounded up it would cost more.
        limits["margin"] = round(limits["margin"] - 0.0001, 4)
    if limits["margin"] <= 0:
        return fails("no margin above 0 keeps enough correct names")
    print("  proposed: " + json.dumps(limits))
    return limits


def shown(value):
    return "none" if value is None else f"{value:.4f}"


def tune_corpus(corpus, contract, splits, stacks=STACKS):
    """{embedder: limits or None}, None = it fails."""
    check_splits_file(corpus)
    proposals = {}
    for stack in stacks:
        embedder = one_origin(corpus, stack, contract)
        datasets = [(load_split(corpus, stack, split, contract), SPLITS[split]) for split in splits]
        print(f"{stack}: {embedder}, splits {', '.join(splits)}")
        limits = propose(datasets)
        for split, (data, groups) in zip(splits, datasets) if limits else ():
            # The rule should make this pass by itself; printed so that a surprise shows before the next split is used.
            print(f"  With these limits, {split}:")
            failures = evaluate(data, groups, limits)
            print("  " + ("passes" if not failures else "FAILS: " + "; ".join(failures)))
            if failures:
                limits = None
                break
        proposals[embedder] = limits
    return proposals


# MARK: score --split own


def score_own(corpus, contract, stacks=STACKS):
    """True when every suggestion was answered and none is wrong. Prints call numbers and P numbers only."""
    root = corpus / "own-calls"
    calls = own_calls(corpus)
    transcripts = [read_json(call / "transcript.json", f"call {n}: transcript") for n, call in enumerate(calls, 1)]
    first = next((n for n, transcript in enumerate(transcripts) if named_people(transcript)), None)
    if first is None or len(calls) < 2:
        raise Problem("own calls: need one with names and another one")
    people = named_people(transcripts[first])
    print(f"{len(calls)} calls, {len(people)} people with a name in call {first + 1}")

    suggestions, passed = {}, True
    for stack in stacks:
        embedder = one_origin(corpus, stack, contract)
        limits = match_limits(contract, embedder)
        labels = [
            read_labels(root / "results" / stack / f"{call.name}.json", f"{stack}, call {n}", "own", call.name,
                        contract)
            for n, call in enumerate(calls, 1)
        ]
        remembered = []
        for number, (_, own) in enumerate(people, 1):
            candidates = [label for label in labels[first] if label["label"] in own and label["vector"]]
            best = max(candidates, key=lambda label: label["speech"], default=None)
            if best and comparable(best, limits):
                remembered.append((f"P{number}", best))
        print(f"{stack}: {embedder}, remembered {', '.join(p for p, _ in remembered) or 'nobody'}")
        if not remembered:
            print("  FAIL: nobody could be remembered, so nothing was tested")
            passed = False
        for n, call in enumerate(calls):
            if n == first:
                continue
            named = []
            for label in labels[n]:
                if not comparable(label, limits):
                    continue
                similar = [(p, best_similarity(label, [sample])) for p, sample in remembered]
                if name := decide(similar, label["agreement"], limits):
                    named.append(name)
                    suggestions.setdefault((call.name, label["label"], name), label["clips"])
            enough = len([label for label in labels[n] if label["enough"]])
            print(f"  call {n + 1}: {len(labels[n])} speakers, {enough} with enough speech, {len(named)} got a name"
                  + (f": {', '.join(named)}" if named else ""))

    answers_file = root / "answers.json"
    answers = read_json(answers_file, "answers.json") if answers_file.exists() else {}
    answer = {key: answers.get(key[0], {}).get(key[1], {}).get(key[2]) for key in suggestions}
    wrong = len([key for key in answer if answer[key] is False])
    waiting = sorted((key for key in answer if answer[key] is None), key=lambda k: (k[0], label_order(k[1]), k[2]))
    write_listening_list(root / "listening-list.md", waiting, suggestions, people)
    print(f"suggestions: {len(suggestions)}, right {len(suggestions) - wrong - len(waiting)}, wrong {wrong}, "
          f"not answered yet {len(waiting)}")
    if waiting:
        print("own-calls/listening-list.md is for the user; then run answer-own with the numbers of the wrong lines")
    passed = passed and not wrong and not waiting
    print("PASS" if passed else "FAIL")
    return passed


def clock(seconds):
    return f"{int(seconds) // 3600}:{int(seconds) // 60 % 60:02}:{int(seconds) % 60:02}"


def write_listening_list(path, waiting, suggestions, people):
    old = path.read_text(encoding="utf-8") if path.exists() else None
    if not waiting:
        path.unlink(missing_ok=True)
        return
    lines = ["# Is this the right person?", "",
             "Listen to the times below in EchoDiar, then reply with the numbers of the wrong lines, or \"none\".", ""]
    for number, key in enumerate(waiting, 1):
        folder, label, person = key
        day = re.match(r"(\d{4}-\d\d-\d\d)_(\d\d)(\d\d)", folder)
        when = f"{day[1]} {day[2]}:{day[3]}" if day else folder
        times = ", ".join(clock(start) for start, _ in suggestions[key][:3])
        speaker = f"Speaker {label[1:]}" if re.fullmatch(r"s\d+", label) else label
        # The comment ties the number to its answer, so nobody has to read the names to store it.
        lines.append(f"{number}. {when}, {speaker}, at {times}: **{people[int(person[1:]) - 1][0]}** "
                     f"<!-- {json.dumps(key)} -->")
    text = "\n".join(lines) + "\n"
    if text != old:
        write_text(path, text)
        if old is not None:
            print("the listening list CHANGED: numbers from the earlier list are no longer valid")


def answer_own(words):
    root = corpus_folder() / "own-calls"
    path = root / "listening-list.md"
    if not path.exists():
        raise Problem("no listening list: run score --split own first")
    found = re.findall(r"^(\d+)\. .*<!-- (\[.*\]) -->$", path.read_text(encoding="utf-8"), re.MULTILINE)
    lines = {int(number): json.loads(key) for number, key in found}
    if not lines:
        raise Problem("the listening list was edited and no line can be read: run score --split own for a new one")
    if words == ["none"]:
        wrong = set()
    elif all(re.fullmatch(r"[0-9]+", word) and int(word) in lines for word in words):
        wrong = {int(word) for word in words}
    else:
        raise Problem(f"give line numbers from 1 to {len(lines)}, or none; nothing was stored")
    file = root / "answers.json"
    answers = read_json(file, "answers.json") if file.exists() else {}
    for number, (folder, label, person) in lines.items():
        answers.setdefault(folder, {}).setdefault(label, {})[person] = number not in wrong
    write_json(file, answers)
    print(f"stored {len(lines)} answers, {len(wrong)} of them wrong")


# MARK: check


def expect(condition, message):
    if not condition:
        raise Problem(f"check: {message}")


def close(a, b):
    return abs(a - b) <= 0.000001


def check_splits():
    seen = {}
    for split, groups in SPLITS.items():
        expect(len(groups) == 6, f"{split} needs 6 groups")
        for group, people in groups.items():
            expect(len(set(people.split())) == 4, f"{group} needs 4 participants")
            for person in people.split():
                expect(person not in seen, f"{person} is in {seen.get(person)} and in {group}")
                seen[person] = group
    expect(len({group for groups in SPLITS.values() for group in groups}) == 18, "a group is listed twice")


def check_contract(contract):
    for case in contract["clipCases"]:
        expect(enough_speech(case["clips"], contract["clipLimits"]) == case["enough"], case["name"])
    for case in contract["vectorCases"]:
        voice, expected = combine(case["clips"]), case["expected"]
        expect((voice is None) == (expected is None), case["name"])
        if voice:
            expect(len(voice[0]) == len(expected["vector"]) and close(voice[1], expected["agreement"])
                   and all(close(a, b) for a, b in zip(voice[0], expected["vector"])), case["name"])
    for case in contract["matchCases"]:
        for speaker in case["speakers"]:
            vector = normalized(as_floats(speaker["vector"]))
            similar = []
            for person in case["people"]:
                samples = [s["vector"] for s in person["samples"] if s["embedder"] == case["embedder"]]
                if samples:
                    similar.append((person["id"], max(similarity(vector, normalized(as_floats(s))) for s in samples)))
            alike = [person for person, s in ranking(similar) if s >= case["limits"]["similarity"]]
            expect(alike == speaker["alike"], f"{case['name']}: alike")
            expect(decide(similar, speaker["agreement"], case["limits"]) == speaker["person"], case["name"])


SYNTHETIC_LIMITS = {"similarity": 0.5, "margin": 0.3, "agreement": 0.6}


def synthetic_vector(person, number, people):
    """0.8 alike to the same person in another meeting, 0.2 to anybody else."""
    vector = [0.0] * (1 + 5 * len(people))
    index = people.index(person)
    vector[0], vector[1 + index] = math.sqrt(0.2), math.sqrt(0.6)
    vector[1 + len(people) + 4 * index + NUMBERS.index(number)] = math.sqrt(0.2)
    return vector


def write_synthetic(corpus, clip_limits):
    """A corpus of the test split where everybody speaks alone in turn and every match is known."""
    write_json(corpus / "splits.json", split_lists())
    everybody = [person for people in SPLITS["test"].values() for person in people.split()]
    for group, people in SPLITS["test"].items():
        for number in NUMBERS:
            meeting = group + number
            turns = [(person, 40 * turn + 10 * seat, 40 * turn + 10 * seat + 8)
                     for turn in range(8) for seat, person in enumerate(people.split())]
            write_json(corpus / "truth" / f"{meeting}.json",
                       [{"participant": p, "start": start, "end": end} for p, start, end in turns])
            speakers = {}
            for seat, person in enumerate(people.split(), 1):
                segments = [[start, end] for p, start, end in turns if p == person]
                speakers[f"s{seat}"] = {
                    "segments": segments, "speechSeconds": 64, "clips": segments, "agreement": 0.9,
                    "vector": synthetic_vector(person, number, everybody), "reason": None}
            lumped = copy.deepcopy(speakers["s1"])
            everything = [[start, end] for _, start, end in turns]
            lumped.update(agreement=0.3, segments=everything, clips=everything[:16])
            for stack in STACKS:
                for condition in (*AUDIO, "lumped"):
                    who = {"s1": lumped} if condition == "lumped" else speakers
                    write_json(corpus / "results" / stack / condition / f"{meeting}.json", {
                        "embedder": f"synthetic-{stack}", "harness": 1, "clipLimits": clip_limits,
                        "condition": condition, "meeting": meeting, "speakers": who})


def check_scoring(contract):
    """Scores and tunes made-up results whose right verdict is known, and plants one fault at a time."""
    contract = {"clipLimits": contract["clipLimits"],
                "matchLimits": {f"synthetic-{stack}": SYNTHETIC_LIMITS for stack in STACKS}}
    groups = list(SPLITS["test"])
    everybody = [person for people in SPLITS["test"].values() for person in people.split()]

    with tempfile.TemporaryDirectory() as folder:
        corpus = Path(folder)
        write_synthetic(corpus, contract["clipLimits"])

        def run(action, *arguments, **options):
            """(result, or the Problem's message; what was printed)"""
            output = io.StringIO()
            with contextlib.redirect_stdout(output):
                try:
                    result = action(corpus, *arguments, **options)
                except Problem as problem:
                    result = str(problem)
            return result, output.getvalue()

        def planted(change, meetings, condition="clean", action=score_corpus, arguments=("test",)):
            """The result with `change` applied to these result files, which are put back afterwards."""
            paths = [corpus / "results/swift" / condition / f"{meeting}.json" for meeting in meetings]
            before = [path.read_text() for path in paths]
            for path, text in zip(paths, before):
                result = json.loads(text)
                if change(result) == "delete":
                    path.unlink()
                else:
                    path.write_text(json.dumps(result))
            outcome = run(action, contract, *arguments, stacks=("swift",))[0]
            for path, text in zip(paths, before):
                path.write_text(text)
            return outcome

        def only(outcome, reason, where=""):
            """Failed for this reason and no other."""
            return isinstance(outcome, list) and outcome and all(reason in line and where in line for line in outcome)

        every_meeting = meetings_of("test")
        failures, output = run(score_corpus, contract, "test")
        expect(failures == [], "a clean set must pass")
        # 72 probes x 23 others x 4 rounds; 96 remembered x (92 - 3) others; three samples: 24 x 23 x 4, 96 x (84 - 1).
        for name, trials in (("clean, one sample", (6624, 6624, 8544)), ("clean, three samples", (2208, 2208, 7968))):
            row = rf"^  {name} +(?:{FULL}|{WITHOUT}|{ONE}) +(\d+)"
            found = [int(n) for n in re.findall(row, output, re.MULTILINE)]
            expect(found == list(trials) * len(STACKS), f"trials of {name}: {found}")

        def wrong_name(result):
            result["speakers"]["s1"]["vector"] = synthetic_vector(everybody[-1], "a", everybody)

        def stranger(result):
            # Segments where nobody is annotated: any name on it is wrong.
            speaker = copy.deepcopy(result["speakers"]["s1"])
            speaker["segments"] = speaker["clips"] = [[1000, 1005], [1010, 1015], [1020, 1025]]
            result["speakers"]["s5"] = speaker

        def mixed(result):
            # s1 is a little more of the second person (64 s) than of the first (56 s), with the voice of the first.
            speaker = result["speakers"]["s1"]
            speaker["segments"] = speaker["segments"][1:] + result["speakers"].pop("s2")["segments"]

        def fragment(result):
            # The first turn of s1 as a speaker of its own, which would be refused.
            speaker = copy.deepcopy(result["speakers"]["s1"])
            speaker.update(segments=speaker["segments"][:1], agreement=0.5)
            result["speakers"]["s1"]["segments"].pop(0)
            result["speakers"] = {"s5": speaker, **result["speakers"]}

        def refused_to_remember(corpus, contract, stacks):
            data = load_split(corpus, stacks[0], "test", contract)
            return remember(data, SPLITS["test"], CONDITIONS[0], "b", SYNTHETIC_LIMITS)[1]["refused"]

        def lose(result):
            for speaker in result["speakers"].values():
                speaker.update(vector=None, agreement=None, reason="noVoice")

        def too_little(result):
            for label in ("s2", "s3", "s4"):
                result["speakers"][label].update(vector=None, agreement=None, reason="tooLittleSpeech", clips=[])

        def set_agreement(value):
            return lambda result: result["speakers"]["s1"].update(agreement=value)

        def set_key(key, value):
            return lambda result: result.update({key: value})

        first, last = groups[0] + "b", groups[-1] + "c"
        expect(only(planted(wrong_name, [first], "opus"), "wrong names", "opus"), "a planted wrong name must fail")
        expect(only(planted(stranger, [first], "array"), "wrong names", "array"), "a name on nobody must fail")
        expect(only(planted(mixed, [first], "m4a"), "wrong names", "m4a"), "a wrong name on a mixed label must fail")
        expect(planted(fragment, [first], action=refused_to_remember, arguments=()) == 0,
               "a person must be remembered from the label that holds most of their speech")
        expect(only(planted(set_agreement(0.9), [last], "lumped"), "lumped accepted"),
               "an accepted lumped meeting must fail")
        expect(only(planted(lose, every_meeting[:5], "lumped"), "too few lumped"),
               "lumped meetings without proof must fail")
        half = [meeting for meeting in every_meeting if meeting[-1] in "cd"]
        expect(only(planted(lose, half, "m4a"), "recall", "m4a,"), "a lost vector must count as a miss")
        most = [meeting for meeting in every_meeting if meeting[-1] != "a"]
        expect(planted(lose, most, "array") == [], "the recall of the array is only reported")
        outcome = planted(too_little, every_meeting, "opus")
        expect(only(outcome, "too few trials", "opus") and len(outcome) == 3, "too few trials must fail")
        expect("missing" in planted(lambda _: "delete", [last], "m4a"), "a missing file must fail")
        expect("clipLimits" in planted(set_key("clipLimits", {**contract["clipLimits"], "maxClips": 17}), [first]),
               "other clip limits must fail")
        expect("different embedders" in planted(set_key("harness", 2), [first]), "a stale result must fail")
        expect("no match limits" in run(score_corpus, {**contract, "matchLimits": {}}, "test")[0],
               "missing limits must fail")

        proposals, _ = run(tune_corpus, contract, ["test"])
        for limits in proposals.values():
            # Halfway between 0.3 and 0.9, halfway between 0.2 and 0.8, and 0.8 - 0.2.
            wanted = {"agreement": 0.6, "similarity": 0.5, "margin": 0.6}
            expect(limits and all(abs(limits[key] - value) < 0.0002 for key, value in wanted.items()),
                   f"tune proposes {limits}")
        for change, condition in ((set_agreement(0.95), "lumped"), (wrong_name, "array")):
            failed = planted(change, [first], condition, tune_corpus, (["test"],))
            expect(failed == {"synthetic-swift": None}, f"tune must fail when no limit is right ({condition})")

    expect(value_refusing(range(20), 0.1) == 2 and value_refusing([1, 2, 3], 0.1) == 1, "tenth percentile")
    expect(value_reached([9, 7, 5], 5) == 5 and value_reached([9, 7], 5) is None, "recall limit")
    expect(halfway(0.2, 0.8) == 0.5 and halfway(0.5, 0.5) is None and halfway(0.8, 0.2) is None, "halfway")


def check_corpus(corpus):
    problems = []
    check_splits_file(corpus)
    for split, groups in SPLITS.items():
        for meeting in meetings_of(split):
            try:
                truth = read_truth(corpus, meeting)
                seconds = {c: caf_seconds(corpus / "audio" / c / f"{meeting}.caf") for c in AUDIO}
            except FileNotFoundError as error:
                problems.append(f"{meeting}: no {Path(error.filename).parent.name} audio")
                continue
            except (Problem, ValueError, struct.error) as error:
                problems.append(f"{meeting}: {error}")
                continue
            if set(truth) != set(groups[meeting[:-1]].split()):
                problems.append(f"{meeting}: truth of other participants")
            if any(turns[-1][1] > seconds["clean"] + 1 for turns in truth.values()):
                problems.append(f"{meeting}: truth goes on after the audio")
            # The array recorder ran a moment longer in some meetings; the copies must match closely.
            if any(abs(length - seconds["clean"]) > (1 if c == "array" else 0.1) for c, length in seconds.items()):
                problems.append(f"{meeting}: the audio files differ in length")
    for number, call in enumerate(own_calls(corpus), 1):
        transcript = read_json(call / "transcript.json", f"own call {number}")
        if not usable(call / "system.caf") or not system_labels(transcript):
            problems.append(f"own call {number}: unusable audio or transcript")
    if problems:
        raise Problem("the corpus is not complete:\n  " + "\n  ".join(problems))
    print(f"corpus: {sum(map(len, split_lists().values()))} meetings, {len(own_calls(corpus))} own calls")


def check(offline):
    contract = load_contract()
    check_splits()
    print("splits: 18 groups, no participant in two sets")
    check_contract(contract)
    print("match rule: gives the answers of voice-matching.json")
    check_scoring(contract)
    print("scoring: right verdict on made-up results")
    if not offline:
        check_corpus(corpus_folder())


# MARK: Command line


def main():
    parser = argparse.ArgumentParser(description="Prepares a public speech corpus and scores voice matching.")
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("fetch").add_argument("--only", metavar="MEETING", help="one meeting, e.g. to try it out")
    commands.add_parser("import-own").add_argument("folders", nargs="+", metavar="FOLDER")
    commands.add_parser("check").add_argument("--offline", action="store_true")
    commands.add_parser("tune").add_argument("--splits", default="tune", choices=("tune", "tune,test"))
    commands.add_parser("score").add_argument("--split", required=True, choices=(*SPLITS, "own"))
    commands.add_parser("answer-own").add_argument("lines", nargs="+", metavar="NUMBER|none")
    options = parser.parse_args()
    os.umask(0o077)
    if options.command == "fetch":
        fetch(options.only)
    elif options.command == "import-own":
        import_own(options.folders)
    elif options.command == "check":
        check(options.offline)
    elif options.command == "tune":
        return all(tune_corpus(corpus_folder(), load_contract(), options.splits.split(",")).values())
    elif options.command == "answer-own":
        answer_own(options.lines)
    elif options.split == "own":
        return score_own(corpus_folder(), load_contract())
    else:
        return not score_corpus(corpus_folder(), load_contract(), options.split)
    return True


if __name__ == "__main__":
    try:
        sys.exit(0 if main() else 1)
    except Problem as problem:
        sys.exit(f"error: {problem}")
    except Exception as error:  # Its text could hold a name from a transcript, so only the place is printed.
        lines = ", ".join(str(frame.lineno) for frame in traceback.extract_tb(error.__traceback__))
        sys.exit(f"error: {type(error).__name__} (lines {lines})")
