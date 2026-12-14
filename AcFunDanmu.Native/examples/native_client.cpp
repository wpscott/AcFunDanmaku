// An example host: links against AcFunDanmu.Native and prints the event stream.
//
// Publish the native library first, then build from the repository root:
//   dotnet publish AcFunDanmu.Native -c Release -r win-x64 -o artifacts/native/win-x64
//   cmake -S AcFunDanmu.Native/examples -B build/example
//   cmake --build build/example --config Release
// Run:
//   build/example/Release/example.exe [config-json-or-@file]

#include <csignal>
#include <cstdio>
#include <fstream>
#include <sstream>
#include <string>

#include "acfundanmu.h"

namespace {

volatile std::sig_atomic_t g_running = 1;

void OnInterrupt(int) { g_running = 0; }

const char* const kDefaultConfig = "{\"privateMessages\":true,\"notifications\":false}";

/// Reads the config argument, or the file named by @path, or the default.
bool ReadConfig(const char* argument, std::string& config)
{
    if (argument == nullptr || *argument == '\0')
    {
        config = kDefaultConfig;
        return true;
    }

    if (*argument != '@')
    {
        config = argument;
        return true;
    }

    std::ifstream file(argument + 1);
    if (!file)
    {
        std::fprintf(stderr, "cannot open config file: %s\n", argument + 1);
        return false;
    }

    std::ostringstream text;
    text << file.rdbuf();
    config = text.str();
    return true;
}

}  // namespace

int main(int argc, char** argv)
{
    std::signal(SIGINT, OnInterrupt);
    std::signal(SIGTERM, OnInterrupt);

    std::string config;
    if (!ReadConfig(argc > 1 ? argv[1] : nullptr, config)) return 1;

    acfun_client* client = acfun_client_create(config.c_str());
    if (client == nullptr)
    {
        std::fprintf(stderr, "acfun_client_create failed\n");
        return 2;
    }

    if (acfun_client_start(client) != 0)
    {
        std::fprintf(stderr, "acfun_client_start failed\n");
        acfun_client_destroy(client);
        return 3;
    }

    while (g_running != 0)
    {
        char* json = nullptr;
        const int result = acfun_client_next_event(client, &json, 500);

        if (result == 1)
        {
            std::printf("%s\n", json);
            std::fflush(stdout);
            acfun_client_string_free(json);
        }
        else if (result < 0)
        {
            std::fprintf(stderr, "acfun_client_next_event failed\n");
            break;
        }
    }

    acfun_client_stop(client);
    acfun_client_destroy(client);
    return 0;
}
