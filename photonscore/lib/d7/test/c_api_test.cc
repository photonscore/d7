/*
    Copyright (c) 2026 Photonscore GmbH

    Licensed under the Apache License, Version 2.0 (the "License");
    you may not use this file except in compliance with the License.
    You may obtain a copy of the License at

        http://www.apache.org/licenses/LICENSE-2.0

    Unless required by applicable law or agreed to in writing, software
    distributed under the License is distributed on an "AS IS" BASIS,
    WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
    See the License for the specific language governing permissions and
    limitations under the License.
*/

#include "photonscore/lib/d7/c_api.h"

#include <gtest/gtest.h>

#include <cstdint>
#include <filesystem>
#include <string>

namespace fs = std::filesystem;

// A failed open leaves a handle with no vault behind it. Freeing it crashed
// once; every call on it returns the open's error, and free lets it go.
TEST(CApiTest, AFailedOpenLeavesAHandleThatFailsAndFrees) {
  const char* path = "c_api_missing.photons";
  fs::remove(path);
  PscrD7OpenOptions oo = {};
  oo.read_only = 1;
  oo.backend = "seven";
  PscrD7* file = nullptr;
  int code = pscr_d7_open(path, &oo, &file);
  ASSERT_NE(0, code);
  ASSERT_NE(nullptr, file);
  std::string error = pscr_d7_last_error(file);
  EXPECT_FALSE(error.empty());

  int32_t x[4] = {};
  PscrD7DatasetInfo di = {"/d1", PSCR_D7_T_INT32, 1, {0, 0, 0}};
  PscrD7DatasetInfo* info = nullptr;
  PscrD7StringList* names = nullptr;
  int size = 0;
  const char* value = nullptr;
  EXPECT_EQ(code, pscr_d7_read(file, "/d1", 0, 4, x));
  EXPECT_EQ(code, pscr_d7_append(file, "/d1", 4, x));
  EXPECT_EQ(code, pscr_d7_create_dataset(file, &di));
  EXPECT_EQ(code, pscr_d7_dataset_names(file, &names));
  EXPECT_EQ(code, pscr_d7_dataset_info(file, "/d1", &info));
  EXPECT_EQ(nullptr, info);
  EXPECT_EQ(code, pscr_d7_attribute_names(file, &names));
  EXPECT_EQ(code, pscr_d7_attribute(file, "a", &size, &value));
  EXPECT_EQ(code, pscr_d7_set_attribute(file, "a", 1, "b"));
  EXPECT_EQ(code, pscr_d7_close(file));
  EXPECT_EQ(error, pscr_d7_last_error(file));
  pscr_d7_free(file);
  pscr_d7_free(nullptr);
  EXPECT_FALSE(fs::exists(path));
}

// The calls a caller makes in order: written, closed, freed, read back
TEST(CApiTest, AFileWrittenThroughTheApiReadsBack) {
  const char* path = "c_api_round_trip.photons";
  fs::remove(path);
  PscrD7OpenOptions wo = {};
  wo.create_if_missing = 1;
  wo.backend = "seven";
  PscrD7* w = nullptr;
  ASSERT_EQ(0, pscr_d7_open(path, &wo, &w)) << pscr_d7_last_error(w);
  PscrD7DatasetInfo di = {"/d1", PSCR_D7_T_INT32, 1, {0, 0, 0}};
  ASSERT_EQ(0, pscr_d7_create_dataset(w, &di)) << pscr_d7_last_error(w);
  const int32_t x[] = {1, 2, 3, 4, 5};
  ASSERT_EQ(0, pscr_d7_append(w, "/d1", 5, x)) << pscr_d7_last_error(w);
  ASSERT_EQ(0, pscr_d7_set_attribute(w, "Comment", 5, "hello"))
      << pscr_d7_last_error(w);
  ASSERT_EQ(0, pscr_d7_close(w)) << pscr_d7_last_error(w);
  pscr_d7_free(w);

  PscrD7OpenOptions ro = {};
  ro.read_only = 1;
  ro.backend = "seven";
  PscrD7* r = nullptr;
  ASSERT_EQ(0, pscr_d7_open(path, &ro, &r)) << pscr_d7_last_error(r);
  PscrD7StringList* names = nullptr;
  ASSERT_EQ(0, pscr_d7_dataset_names(r, &names));
  ASSERT_NE(nullptr, names);
  EXPECT_EQ("/d1", std::string(names->value, names->value_length));
  PscrD7DatasetInfo* info = nullptr;
  ASSERT_EQ(0, pscr_d7_dataset_info(r, "/d1", &info));
  ASSERT_NE(nullptr, info);
  EXPECT_EQ(PSCR_D7_T_INT32, info->type);
  EXPECT_EQ(1, info->rank);
  EXPECT_EQ(5, info->size[0]);
  int32_t back[5] = {};
  ASSERT_EQ(0, pscr_d7_read(r, "/d1", 0, 5, back)) << pscr_d7_last_error(r);
  for (int i = 0; i < 5; i++) {
    EXPECT_EQ(x[i], back[i]);
  }
  int size = 0;
  const char* value = nullptr;
  ASSERT_EQ(0, pscr_d7_attribute(r, "Comment", &size, &value));
  EXPECT_EQ("hello", std::string(value, size));
  EXPECT_NE(0, pscr_d7_dataset_info(r, "/none", &info));
  EXPECT_EQ(nullptr, info);
  pscr_d7_free(r);
  fs::remove(path);
}
