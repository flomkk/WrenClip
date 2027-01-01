// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
#pragma once

#include <functional>
#include <string>
#include <vector>

namespace wrenclip {

// A segment of the finished clip. Times in seconds of the original.
struct EditSegment {
  double start = 0, end = 0;
  int source = 0;          // 0 = the clip itself, from 1 on EditSpec::sources; start and end are seconds of that file
  double under = 0;        // the end lies this many seconds (finished clip) under the start of the next segment: both run, one fades into the other
  double speed = 1;        // 0,25 … 4
  double volumeDb = 0;     // in addition to the track volume
  double fadeIn = 0, fadeOut = 0;  // seconds in the finished clip (video from/to black and audio)
  bool ramp = false;       // ease the speed in and out at the start and end of the segment
  double rampStart = -1, rampEnd = -1;  // range of the ramp if the segment is only a piece of it (split); -1 = start/end
  bool gap = false;        // gap: black picture and silence instead of the original

  // --- effects per segment (Agent 3): motion, transition at the start, reverse, freeze frame
  std::string transition;  // "" | "dissolve" | "dipBlack" | "dipWhite" | see PictureFx.cpp: transition from the previous segment to this one
  double transitionLen = 0;  // seconds in the finished clip
  bool reverse = false;    // play in reverse (audio too)
  bool freeze = false;     // freeze frame: the first picture of the segment stays the whole time, audio is silent
  // motion: position as a fraction of picture width/height (0 = center), scale 1 = 100 %, rotation in degrees, opacity 0 … 1
  double posX = 0, posY = 0, scale = 1, rotation = 0, opacity = 1;
  struct Key {             // keyframe; time in seconds of the original, linearly blended in between
    double t = 0, posX = 0, posY = 0, scale = 1, rotation = 0, opacity = 1, volumeDb = 0;
  };
  bool smooth = false;     // motion between keyframes starts and ends softly
  struct Pace {            // speed curve: at this time of the original this speed, softly blended in between
    double t = 0, speed = 1;
  };
  std::vector<Pace> curve; // not empty: replaces speed and ramp; points may lie outside the segment (after a cut)
  std::vector<Key> keys;   // not empty: replace the fixed values above; volumeDb is added to the segment volume
  // internal, set by the core from the transition (not read from the file): fade at start/end with constant power in the audio
  double fxIn = 0, fxOut = 0, ghost = 0;
  double partFrom = 0, partLength = 0;  // the segment is a piece (body or overlapping end): where it begins in the whole one, and how long that is
  bool fxInVideo = false, fxInWhite = false, fxOutVideo = false, fxOutWhite = false;
  bool HasMotion() const {
    return keys.size() > 0 || posX != 0 || posY != 0 || scale != 1 || rotation != 0 || opacity != 1;
  }
};

// color like Lumetri "Basic correction" and "Creative". All values 0 = unchanged (saturation 100).
struct EditColor {
  double exposure = 0;     // stops, -3 … 3
  double contrast = 0, highlights = 0, shadows = 0, whites = 0, blacks = 0;  // -100 … 100
  double temperature = 0, tint = 0;                  // -100 … 100 (temperature + = warmer, tint + = magenta)
  double saturation = 100, vibrance = 0;             // 0 … 200, -100 … 100
  double sharpen = 0;      // 0 … 100
  double vignette = 0;     // -100 … 100 (+ = dark edges)
  double fade = 0;         // 0 … 100, lifts the black
  bool Active() const {
    return exposure != 0 || contrast != 0 || highlights != 0 || shadows != 0 || whites != 0 || blacks != 0 || temperature != 0 ||
           tint != 0 || saturation != 100 || vibrance != 0 || sharpen != 0 || vignette != 0 || fade != 0;
  }
};

// A text layer over the finished picture. Times in seconds of the finished clip.
struct EditTitle {
  std::string text;        // multiple lines with \n
  double start = 0, end = 0;
  std::string font = "Segoe UI";
  double size = 0.08;      // font height as a fraction of picture height
  unsigned color = 0xFFFFFF, outlineColor = 0x000000;  // 0xRRGGBB
  double x = 0.5, y = 0.85;  // center of the text as a fraction of the picture
  bool bold = true, italic = false, shadow = true;
  double outline = 0;      // outline width as a fraction of font height (0 … 0.2)
  double fadeIn = 0, fadeOut = 0;
  double pitch = 0, baseline = 0;  // line distance and baseline in parts of the font size, as the preview has them; 0 = as the font says
  int box = -1;            // color of a box behind the text, -1 = none
  int glow = -1;           // color of a soft light around the letters, -1 = none
  std::string animation;   // type, count, pop, rise, slide; otherwise it is simply there
};

// An effect on the finished picture, below the texts (kinds: PictureFx.cpp). Times in seconds of the finished clip,
// x, y = center and w, h = size of the area it applies to, as fractions of the whole picture.
struct EditEffect {
  std::string kind;
  double start = 0, end = 0;
  double strength = 0.5;   // 0 … 1
  double x = 0.5, y = 0.5, w = 1, h = 1;
};

// A picture, a shape or a small video on top of the finished picture, below the texts. The window draws it (form, frame, color) and
// hands over the pixels: raw BGRA, multiplied by the opacity. Times in seconds of the finished clip.
struct EditPicture {
  double start = 0, end = 0, fadeIn = 0, fadeOut = 0;
  std::string image;       // file with the pixels; for a video only what lies over it (the frame)
  int imageW = 0, imageH = 0;
  std::string video, mask; // video file, and pixels of the same size whose opacity is its form
  double x = 0.5, y = 0.5, w = 0.3, rotation = 0, opacity = 1;  // center and width as fractions of the picture, degrees
  bool smooth = false;
  std::vector<EditSegment::Key> keys;  // t = seconds since start, posX/posY = center, scale = width
};

// Music, a noise or a spoken comment on the music track. Times in seconds of the finished clip, from = second of the file.
struct EditSound {
  std::string file;
  double start = 0, end = 0, from = 0, gainDb = 0, fadeIn = 0, fadeOut = 0;
  bool duck = false;  // becomes quieter as given by EditSpec::duck
};
struct EditLevel {
  double t = 0, db = 0;
};

// audio: levels and effect on the whole clip
struct EditAudio {
  bool normalize = false;  // raise or lower the peak level of each track to normalizeDb
  double normalizeDb = -1;
  double noise = 0;        // noise reduction 0 … 100
  bool compressor = false, limiter = false;
};

// output: presets (frame rate, bitrate), audio only
struct EditOutput {
  double fps = 0;          // 0 = like the source
  int bitrateKbps = 0;     // 0 = according to "quality"
  int audioKbps = 192;
  bool audioOnly = false;
  bool gif = false;        // animated GIF without audio (extension .gif); fps and gifSize apply
  int gifSize = 480;       // longer side of the GIF in pixels; never enlarged
  bool mixTracks = false;  // mix all enabled audio tracks into one track (saves data rate)
  long long maxBytes = 0;  // hard upper limit of the file size (Discord): limit the data rate with a VBV buffer; RunEdit checks and re-encodes if needed
};

struct EditTrack {
  double gainDb = 0;
  bool mute = false;       // track is dropped from the finished clip
  std::string channels;    // "" = stereo like the source | "left" | "right" | "mix": this channel or the mix on both sides
};

struct EditSpec {
  std::vector<EditSegment> segments;
  std::vector<std::string> sources;    // further clips in the same video; their picture is fitted into that of the first
  std::vector<EditTrack> tracks;       // audio tracks in file order; missing ones stay unchanged
  double cropX = 0, cropY = 0, cropW = 1, cropH = 1;  // fraction of the picture
  int maxHeight = 0;                   // 0 = resolution of the crop
  std::string codec = "h264";          // h264 | hevc
  int quality = 1;                     // 0 = high, 1 = medium, 2 = small
  EditColor color;
  std::vector<EditTitle> titles;
  std::vector<EditEffect> effects;
  std::vector<EditPicture> pictures;
  std::vector<EditSound> sounds;
  std::vector<EditLevel> duck;         // how much quieter the music is while someone speaks, in order of time
  EditAudio audio;
  EditOutput output;
};

struct EditResult {
  double durationSec = 0;
  int width = 0, height = 0;
  std::string encoder;
  std::vector<std::string> warnings;  // e.g. segments that reached beyond the end of the file and were trimmed
};

// Assembles the segments frame-accurately into a new clip (decode, edit, re-encode;
// hardware encoder, otherwise x264). Throws std::runtime_error; an incomplete output file is deleted by the caller.
EditResult RenderEdit(const std::string& inPath, const std::wstring& outFile, const EditSpec& spec,
                      const std::function<void(double)>& onProgress);

// A single frame of the edit view with all picture effects (color, motion, titles) as BMP, for the preview.
// sequenceSec: time in the finished clip. Throws std::runtime_error.
void RenderStill(const std::string& inPath, const std::wstring& outFile, const EditSpec& spec, double sequenceSec, int maxWidth);

struct WaveTrack {
  std::string name;
  std::vector<int> peaks;  // 0 … 100 per time slice
};

struct WaveInfo {
  double durationSec = 0, fps = 0;
  int width = 0, height = 0;
  std::vector<WaveTrack> tracks;
};

// Peak values of all audio tracks for the timeline, plus key data of the video.
WaveInfo ReadWaveform(const std::string& inPath, int buckets);

} // namespace wrenclip
