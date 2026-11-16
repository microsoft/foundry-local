// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
#pragma once

#include <cstdint>
#include <utility>
#include <vector>

namespace fl::test {

struct MalformedImage {
  const char* name;
  const char* format;
  const char* base64;
  std::vector<std::uint8_t> bytes;
};

inline std::vector<MalformedImage> MalformedImages() {
  constexpr char kValidPng[] =
      "\x89\x50\x4e\x47\x0d\x0a\x1a\x0a\x00\x00\x00\x0d\x49\x48\x44\x52"
      "\x00\x00\x00\x40\x00\x00\x00\x40\x08\x02\x00\x00\x00\x25\x0b\xe6"
      "\x89\x00\x00\x00\x6f\x49\x44\x41\x54\x78\x9c\xed\xcf\x01\x09\x00"
      "\x00\x0c\x84\xc0\xef\x5f\x7a\x8b\x21\x82\x70\x01\x74\xb7\xa9\xf1"
      "\x05\x0d\xc8\xf1\x05\x0d\xc8\xf1\x05\x0d\xc8\xf1\x05\x0d\xc8\xf1"
      "\x05\x0d\xc8\xf1\x05\x0d\xc8\xf1\x05\x0d\xc8\xf1\x05\x0d\xc8\xf1"
      "\x05\x0d\xc8\xf1\x05\x0d\xc8\xf1\x05\x0d\xc8\xf1\x05\x0d\xc8\xf1"
      "\x05\x0d\xc8\xf1\x05\x0d\xc8\xf1\x05\x0d\xc8\xf1\x05\x0d\xc8\xf1"
      "\x05\x0d\xc8\xf1\x05\x0d\xc8\xf1\x05\x0d\xc8\xf1\x05\x0d\xc8\xf1"
      "\x05\x0d\xc8\x3d\xa9\xdc\xf0\xe2\xc3\x42\x2b\x71\x00\x00\x00\x00"
      "\x49\x45\x4e\x44\xae\x42\x60\x82";
  std::vector<std::uint8_t> missing_end(kValidPng, kValidPng + sizeof(kValidPng) - 13);
  std::vector<std::uint8_t> corrupt_header(kValidPng, kValidPng + sizeof(kValidPng) - 1);
  corrupt_header[29] ^= 0xff;

  return {
      {"invalid signature", "jpeg", "AAAAAAAAAAA=", {0, 0, 0, 0, 0, 0, 0, 0}},
      {"JPEG exhausted marker", "jpeg", "/9j/4P//AAA=", {0xff, 0xd8, 0xff, 0xe0, 0xff, 0xff, 0x00, 0x00}},
      {"JPEG truncated table", "jpeg", "/9j/2wBDAAA=", {0xff, 0xd8, 0xff, 0xdb, 0x00, 0x43, 0x00, 0x00}},
      {"PNG signature only", "png", "iVBORw0KGgo=", {0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a}},
      {"PNG missing end chunk", "png",
       "iVBORw0KGgoAAAANSUhEUgAAAEAAAABACAIAAAAlC+aJAAAAb0lEQVR4nO3PAQkAAAyEwO9feoshgnABdLep8QUNyPEFDcjx"
       "BQ3I8QUNyPEFDcjxBQ3I8QUNyPEFDcjxBQ3I8QUNyPEFDcjxBQ3I8QUNyPEFDcjxBQ3I8QUNyPEFDcjxBQ3I8QUNyPEFDcjx"
       "BQ3IPanc8OLDQitx",
       std::move(missing_end)},
      {"PNG corrupt header checksum", "png",
       "iVBORw0KGgoAAAANSUhEUgAAAEAAAABACAIAAADaC+aJAAAAb0lEQVR4nO3PAQkAAAyEwO9feoshgnABdLep8QUNyPEFDcjx"
       "BQ3I8QUNyPEFDcjxBQ3I8QUNyPEFDcjxBQ3I8QUNyPEFDcjxBQ3I8QUNyPEFDcjxBQ3I8QUNyPEFDcjxBQ3I8QUNyPEFDcjx"
       "BQ3IPanc8OLDQitxAAAAAElFTkSuQmCC",
       std::move(corrupt_header)},
  };
}

}  // namespace fl::test
