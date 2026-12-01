#define NOMINMAX
#include <windows.h>
#include <mmdeviceapi.h>
#include <audioclient.h>
#include <avrt.h>
#include <functiondiscoverykeys_devpkey.h>
#include <ksmedia.h>
#include <wrl/client.h>

#include <atomic>
#include <chrono>
#include <condition_variable>
#include <cstdint>
#include <deque>
#include <fstream>
#include <iostream>
#include <mutex>
#include <string>
#include <thread>
#include <vector>
#include <algorithm>
#include <cmath>
#include <limits>


#include "audio_core.hpp"

using Microsoft::WRL::ComPtr;
using namespace std::chrono_literals;

namespace {

void log_hr(const char* stage, HRESULT hr) {
    std::cerr << stage << " hr=0x" << std::hex
              << static_cast<unsigned long>(hr) << std::dec << "\n";
}


class SampleQueue {
    std::mutex mutex_;
    std::condition_variable cv_;
    std::deque<float> samples_;
public:
    void push(const std::vector<float>& samples) {
        if (samples.empty()) return;
        {
            std::lock_guard<std::mutex> lock(mutex_);
            samples_.insert(samples_.end(), samples.begin(), samples.end());
        }
        cv_.notify_all();
    }

    // Copies up to n samples into dst; returns how many were available.
    size_t take(float* dst, size_t n) {
        std::lock_guard<std::mutex> lock(mutex_);
        const size_t count = std::min(n, samples_.size());
        std::copy_n(samples_.begin(), count, dst);
        samples_.erase(samples_.begin(), samples_.begin() + static_cast<std::ptrdiff_t>(count));
        return count;
    }

    // Drops the oldest samples so at most `keep` remain (clock-drift guard).
    void trim_to(size_t keep) {
        std::lock_guard<std::mutex> lock(mutex_);
        if (samples_.size() > keep)
            samples_.erase(samples_.begin(), samples_.begin() + static_cast<std::ptrdiff_t>(samples_.size() - keep));
    }

    size_t size() {
        std::lock_guard<std::mutex> lock(mutex_);
        return samples_.size();
    }

    void clear() {
        std::lock_guard<std::mutex> lock(mutex_);
        samples_.clear();
    }

    void wake() { cv_.notify_all(); }
};

// Streaming linear-interpolation resampler (device rate -> 48 kHz output rate).
class LinearResampler {
    double step_;
    double pos_ = 0.0;
    float last_ = 0.0f;
    bool primed_ = false;
public:
    LinearResampler(uint32_t in_rate, uint32_t out_rate)
        : step_(static_cast<double>(in_rate) / static_cast<double>(out_rate)) {}

    std::vector<float> process(const std::vector<float>& input) {
        if (std::abs(step_ - 1.0) < 1e-9 || input.empty()) return input;
        // Virtual signal: [last sample of previous block] + input.
        std::vector<float> buf;
        buf.reserve(input.size() + 1);
        buf.push_back(primed_ ? last_ : input.front());
        buf.insert(buf.end(), input.begin(), input.end());
        std::vector<float> out;
        out.reserve(static_cast<size_t>(input.size() / step_) + 2);
        while (pos_ + 1.0 < static_cast<double>(buf.size())) {
            const size_t i = static_cast<size_t>(pos_);
            const float f = static_cast<float>(pos_ - static_cast<double>(i));
            out.push_back(buf[i] * (1.0f - f) + buf[i + 1] * f);
            pos_ += step_;
        }
        pos_ -= static_cast<double>(buf.size() - 1);
        last_ = buf.back();
        primed_ = true;
        return out;
    }
};

constexpr uint32_t kOutputRate = 48000;
constexpr uint32_t kSourcesRate = 16000;  // speech-recognition rate for <name>.sources.wav

// 48 kHz -> 16 kHz: windowed-sinc low-pass, then keep every third sample.
// Stateful, so consecutive blocks join seamlessly.
class Decimate3 {
    std::vector<float> taps_;
    std::vector<float> history_;
    size_t phase_ = 0;
public:
    Decimate3() {
        const int half = 24;
        const double cutoff = 0.45 / 3.0;  // of the 48 kHz sample rate (~7.2 kHz)
        double sum = 0.0;
        for (int n = -half; n <= half; ++n) {
            const double x = 2.0 * cutoff * n;
            const double sinc = n == 0 ? 1.0 : std::sin(3.14159265358979 * x) / (3.14159265358979 * x);
            const double window = 0.54 + 0.46 * std::cos(3.14159265358979 * n / half);
            taps_.push_back(static_cast<float>(2.0 * cutoff * sinc * window));
            sum += taps_.back();
        }
        for (auto& t : taps_) t = static_cast<float>(t / sum);
        history_.assign(taps_.size() - 1, 0.0f);
    }

    void process(const std::vector<float>& in, std::vector<float>& out) {
        out.clear();
        std::vector<float> x(history_);
        x.insert(x.end(), in.begin(), in.end());
        const size_t valid = x.size() - taps_.size() + 1;
        for (size_t i = phase_; i < valid; i += 3) {
            float acc = 0.0f;
            for (size_t k = 0; k < taps_.size(); ++k) acc += x[i + k] * taps_[k];
            out.push_back(acc);
        }
        phase_ = (phase_ + 3 - valid % 3) % 3;
        history_.assign(x.end() - static_cast<std::ptrdiff_t>(taps_.size() - 1), x.end());
    }
};

class WavWriter {
    std::ofstream file_;
    uint32_t data_bytes_ = 0;
    uint32_t sample_rate_ = 48000;

    void write_header() {
        const uint32_t riff_size = 36u + data_bytes_;
        const uint32_t fmt_size = 16;
        const uint16_t pcm = 1;
        const uint16_t channels = 2;
        const uint16_t bits = 16;
        const uint16_t block_align = channels * bits / 8;
        const uint32_t byte_rate = sample_rate_ * block_align;
        file_.seekp(0);
        file_.write("RIFF", 4);
        file_.write(reinterpret_cast<const char*>(&riff_size), 4);
        file_.write("WAVEfmt ", 8);
        file_.write(reinterpret_cast<const char*>(&fmt_size), 4);
        file_.write(reinterpret_cast<const char*>(&pcm), 2);
        file_.write(reinterpret_cast<const char*>(&channels), 2);
        file_.write(reinterpret_cast<const char*>(&sample_rate_), 4);
        file_.write(reinterpret_cast<const char*>(&byte_rate), 4);
        file_.write(reinterpret_cast<const char*>(&block_align), 2);
        file_.write(reinterpret_cast<const char*>(&bits), 2);
        file_.write("data", 4);
        file_.write(reinterpret_cast<const char*>(&data_bytes_), 4);
        file_.seekp(0, std::ios::end);
    }
public:
    bool open(const std::string& requested_path, uint32_t sample_rate) {
        char absolute[MAX_PATH]{};
        const DWORD n = GetFullPathNameA(requested_path.c_str(), MAX_PATH, absolute, nullptr);
        const std::string path = n ? std::string(absolute, n) : requested_path;
        std::cerr << "wav_open path=" << path << "\n";
        sample_rate_ = sample_rate;
        file_.open(path, std::ios::binary | std::ios::trunc);
        if (!file_) return false;
        char blank[44]{};
        file_.write(blank, sizeof(blank));
        write_header();
        return static_cast<bool>(file_);
    }

    bool write_pcm16(const std::vector<int16_t>& pcm) {
        if (!file_) return false;
        const auto bytes = static_cast<uint32_t>(pcm.size() * sizeof(int16_t));
        file_.write(reinterpret_cast<const char*>(pcm.data()), bytes);
        data_bytes_ += bytes;
        return static_cast<bool>(file_);
    }

    bool close() {
        if (!file_) return false;
        write_header();
        file_.close();
        std::cerr << "wav_close data_bytes=" << data_bytes_ << "\n";
        return true;
    }
};

std::wstring endpoint_name(IMMDevice* device) {
    ComPtr<IPropertyStore> store;
    PROPVARIANT value;
    PropVariantInit(&value);
    if (FAILED(device->OpenPropertyStore(STGM_READ, &store)) ||
        FAILED(store->GetValue(PKEY_Device_FriendlyName, &value))) {
        PropVariantClear(&value);
        return L"";
    }
    std::wstring result = value.vt == VT_LPWSTR && value.pwszVal ? value.pwszVal : L"";
    PropVariantClear(&value);
    return result;
}

ComPtr<IMMDevice> find_endpoint(IMMDeviceEnumerator* enumerator, EDataFlow flow, const wchar_t* preferred) {
    ComPtr<IMMDeviceCollection> collection;
    HRESULT hr = enumerator->EnumAudioEndpoints(flow, DEVICE_STATE_ACTIVE, &collection);
    if (FAILED(hr)) { log_hr("EnumAudioEndpoints", hr); return {}; }
    UINT count = 0;
    hr = collection->GetCount(&count);
    if (FAILED(hr)) { log_hr("GetCount", hr); return {}; }
    for (UINT i = 0; i < count; ++i) {
        ComPtr<IMMDevice> device;
        if (FAILED(collection->Item(i, &device))) continue;
        const std::wstring name = endpoint_name(device.Get());
        if (name.find(preferred) != std::wstring::npos &&
            (flow == eRender || name.find(L"Microphone") != std::wstring::npos)) return device;
    }
    ComPtr<IMMDevice> fallback;
    hr = enumerator->GetDefaultAudioEndpoint(flow, eConsole, &fallback);
    if (FAILED(hr)) log_hr("GetDefaultAudioEndpoint", hr);
    return fallback;
}

struct CaptureArgs {
    ComPtr<IAudioClient> client;
    WAVEFORMATEX* format = nullptr;
    SampleQueue* queue = nullptr;
    std::atomic<bool>* running = nullptr;
    bool loopback = false;
    const char* label = "capture";
    float* level = nullptr;
};

float read_sample(const BYTE* address, WORD bits, bool is_float) {
    if (is_float && bits == 32) return *reinterpret_cast<const float*>(address);
    if (!is_float && bits == 16) return static_cast<float>(*reinterpret_cast<const int16_t*>(address)) / 32768.0f;
    if (!is_float && bits == 32) return static_cast<float>(*reinterpret_cast<const int32_t*>(address)) / 2147483648.0f;
    return 0.0f;
}

bool format_is_float(const WAVEFORMATEX* format) {
    if (format->wFormatTag == WAVE_FORMAT_IEEE_FLOAT) return true;
    if (format->wFormatTag == WAVE_FORMAT_EXTENSIBLE && format->cbSize >= 22) {
        const auto* ext = reinterpret_cast<const WAVEFORMATEXTENSIBLE*>(format);
        return IsEqualGUID(ext->SubFormat, KSDATAFORMAT_SUBTYPE_IEEE_FLOAT) != FALSE;
    }
    return false;
}

void capture_thread(CaptureArgs args) {
    HRESULT hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    HANDLE avrt = nullptr;
    auto cleanup = [&] {
        if (avrt) AvRevertMmThreadCharacteristics(avrt);
        if (args.format) CoTaskMemFree(args.format);
        args.queue->wake();
        CoUninitialize();
    };

    const DWORD flags = args.loopback ? AUDCLNT_STREAMFLAGS_LOOPBACK : 0;
    hr = args.client->Initialize(AUDCLNT_SHAREMODE_SHARED, flags, 10000000, 0, args.format, nullptr);

    if (FAILED(hr)) { log_hr(args.loopback ? "loopback Initialize" : "microphone Initialize", hr); cleanup(); return; }

    ComPtr<IAudioCaptureClient> capture;
    hr = args.client->GetService(__uuidof(IAudioCaptureClient), reinterpret_cast<void**>(capture.GetAddressOf()));

    if (FAILED(hr) || !capture) { log_hr(args.loopback ? "loopback GetService" : "microphone GetService", hr); cleanup(); return; }

    hr = args.client->Start();

    if (FAILED(hr)) { log_hr(args.loopback ? "loopback Start" : "microphone Start", hr); cleanup(); return; }
    std::cerr << args.label << " started rate=" << args.format->nSamplesPerSec
              << " channels=" << args.format->nChannels
              << " bits=" << args.format->wBitsPerSample << "\n";

    const bool is_float = format_is_float(args.format);
    LinearResampler resampler(args.format->nSamplesPerSec, kOutputRate);
    const size_t bytes_per_sample = args.format->nBlockAlign / args.format->nChannels;
    uint64_t frames_seen = 0;
    while (args.running->load()) {
        UINT32 packet_frames = 0;
        hr = capture->GetNextPacketSize(&packet_frames);
        if (FAILED(hr)) { log_hr(args.loopback ? "loopback GetNextPacketSize" : "microphone GetNextPacketSize", hr); break; }
        if (packet_frames == 0) { std::this_thread::sleep_for(2ms); continue; }

        while (packet_frames > 0 && args.running->load()) {
            BYTE* data = nullptr;
            DWORD buffer_flags = 0;
            UINT64 device_position = 0;
            UINT64 qpc_position = 0;
            const UINT32 requested = packet_frames;
            hr = capture->GetBuffer(&data, &packet_frames, &buffer_flags, &device_position, &qpc_position);
            if (FAILED(hr)) { log_hr(args.loopback ? "loopback GetBuffer" : "microphone GetBuffer", hr); break; }

            std::vector<float> mono(packet_frames, 0.0f);
            if ((buffer_flags & AUDCLNT_BUFFERFLAGS_SILENT) == 0 && data != nullptr) {
                for (UINT32 frame = 0; frame < packet_frames; ++frame) {
                    float sum = 0.0f;
                    for (WORD channel = 0; channel < args.format->nChannels; ++channel) {
                        const BYTE* sample = data + frame * args.format->nBlockAlign + channel * bytes_per_sample;
                        sum += read_sample(sample, args.format->wBitsPerSample, is_float);
                    }
                    mono[frame] = std::clamp(sum / static_cast<float>(args.format->nChannels), -1.0f, 1.0f);
                }
            }
            args.queue->push(resampler.process(mono));
            if (args.level) {
                float peak = 0.0f;
                for (float sample : mono) peak = std::max(peak, std::abs(sample));
                *args.level = std::max(*args.level * 0.75f, peak);
            }
            frames_seen += packet_frames;
            hr = capture->ReleaseBuffer(packet_frames);
            if (FAILED(hr)) { log_hr(args.loopback ? "loopback ReleaseBuffer" : "microphone ReleaseBuffer", hr); break; }
            packet_frames = 0;
            hr = capture->GetNextPacketSize(&packet_frames);
            if (FAILED(hr)) { log_hr(args.loopback ? "loopback GetNextPacketSize" : "microphone GetNextPacketSize", hr); break; }
            (void)requested;
        }
    }
    std::cerr << args.label << " frames=" << frames_seen << "\n";
    hr = args.client->Stop();
    if (FAILED(hr) && hr != AUDCLNT_E_NOT_INITIALIZED) log_hr(args.loopback ? "loopback Stop" : "microphone Stop", hr);

    cleanup();
}

bool inspect_format(const char* label, WAVEFORMATEX* format) {
    if (!format || format->nChannels == 0 || format->nBlockAlign == 0 || format->nSamplesPerSec == 0) return false;
    std::cerr << label << " format tag=" << format->wFormatTag
              << " rate=" << format->nSamplesPerSec
              << " channels=" << format->nChannels
              << " bits=" << format->wBitsPerSample
              << " block=" << format->nBlockAlign << "\n";
    return true;
}

} // namespace

int main(int argc, char** argv) {

    std::cerr << "boot\n";
    HRESULT hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    if (FAILED(hr) && hr != RPC_E_CHANGED_MODE) { log_hr("main CoInitializeEx", hr); return 3; }

    ComPtr<IMMDeviceEnumerator> enumerator;
    hr = CoCreateInstance(__uuidof(MMDeviceEnumerator), nullptr, CLSCTX_ALL, IID_PPV_ARGS(&enumerator));
    if (FAILED(hr)) { log_hr("CoCreateInstance MMDeviceEnumerator", hr); return 3; }

    if (argc > 1 && std::string(argv[1]) == "--devices") {
        for (const auto flow : {eRender, eCapture}) {
            ComPtr<IMMDeviceCollection> collection;
            if (FAILED(enumerator->EnumAudioEndpoints(flow, DEVICE_STATE_ACTIVE, &collection))) continue;
            UINT count = 0; collection->GetCount(&count);
            for (UINT i = 0; i < count; ++i) {
                ComPtr<IMMDevice> device; collection->Item(i, &device);
                std::wcout << (flow == eRender ? L"Render: " : L"Capture: ") << endpoint_name(device.Get()) << L"\n";
            }
        }
        if (SUCCEEDED(hr)) CoUninitialize();
        return 0;
    }

    // Recording devices for the app's microphone picker, one per line (UTF-8):
    // <endpoint id> TAB <name> TAB <flags: "d" = Windows default device,
    // "c" = Windows default communications device, "-" = neither>
    if (argc > 1 && std::string(argv[1]) == "--list-mics") {
        auto default_id = [&](ERole role) {
            std::wstring result;
            ComPtr<IMMDevice> def;
            if (SUCCEEDED(enumerator->GetDefaultAudioEndpoint(eCapture, role, &def))) {
                LPWSTR id = nullptr;
                if (SUCCEEDED(def->GetId(&id)) && id) { result = id; CoTaskMemFree(id); }
            }
            return result;
        };
        const std::wstring console_id = default_id(eConsole), comms_id = default_id(eCommunications);
        ComPtr<IMMDeviceCollection> collection;
        if (SUCCEEDED(enumerator->EnumAudioEndpoints(eCapture, DEVICE_STATE_ACTIVE, &collection))) {
            UINT count = 0; collection->GetCount(&count);
            for (UINT i = 0; i < count; ++i) {
                ComPtr<IMMDevice> device;
                if (FAILED(collection->Item(i, &device))) continue;
                LPWSTR id = nullptr;
                if (FAILED(device->GetId(&id)) || !id) continue;
                std::wstring flags = std::wstring(console_id == id ? L"d" : L"") + (comms_id == id ? L"c" : L"");
                if (flags.empty()) flags = L"-";
                std::wstring line = std::wstring(id) + L"\t" + endpoint_name(device.Get()) + L"\t" + flags + L"\n";
                CoTaskMemFree(id);
                const int n = WideCharToMultiByte(CP_UTF8, 0, line.c_str(), static_cast<int>(line.size()), nullptr, 0, nullptr, nullptr);
                std::string utf8(static_cast<size_t>(n), '\0');
                WideCharToMultiByte(CP_UTF8, 0, line.c_str(), static_cast<int>(line.size()), utf8.data(), n, nullptr, nullptr);
                fwrite(utf8.data(), 1, utf8.size(), stdout);
            }
        }
        fflush(stdout);
        if (SUCCEEDED(hr)) CoUninitialize();
        return 0;
    }

    const std::string output = argc > 1 ? argv[1] : "pedro-audio.wav";
    int seconds = 0;
    std::string stop_event_name;
    std::string pause_event_name;
    std::string control_id;
    std::string mic_id;   // endpoint id from --list-mics; empty = the Windows default communications device
    for (int i = 1; i + 1 < argc; ++i) {
        if (std::string(argv[i]) == "--seconds") seconds = std::max(1, std::stoi(argv[i + 1]));
        if (std::string(argv[i]) == "--stop-event") stop_event_name = argv[i + 1];
        if (std::string(argv[i]) == "--pause-event") pause_event_name = argv[i + 1];
        if (std::string(argv[i]) == "--control-id") control_id = argv[i + 1];
        if (std::string(argv[i]) == "--mic-id") mic_id = argv[i + 1];
    }
    bool use_mic = true;
    for (int i = 1; i < argc; ++i)
        if (std::string(argv[i]) == "--no-mic") use_mic = false;
    bool want_sources = true;  // <name>.sources.wav provides separate tracks for transcription
    for (int i = 1; i < argc; ++i)
        if (std::string(argv[i]) == "--no-sources") want_sources = false;
    bool write_wav = true;  // --no-wav: transcript only, keep capturing for levels/sources
    for (int i = 1; i < argc; ++i)
        if (std::string(argv[i]) == "--no-wav") write_wav = false;
    HANDLE stop_event = stop_event_name.empty() ? nullptr : OpenEventA(SYNCHRONIZE, FALSE, stop_event_name.c_str());
    HANDLE pause_event = pause_event_name.empty() ? nullptr : OpenEventA(SYNCHRONIZE, FALSE, pause_event_name.c_str());
    HANDLE control_mapping = control_id.empty() ? nullptr : OpenFileMappingA(FILE_MAP_ALL_ACCESS, FALSE, ("Local\\RSPAudioLevels_" + control_id).c_str());
    float* levels = control_mapping ? static_cast<float*>(MapViewOfFile(control_mapping, FILE_MAP_ALL_ACCESS, 0, 0, sizeof(float) * 2)) : nullptr;

    ComPtr<IMMDevice> render = find_endpoint(enumerator.Get(), eRender, L"Poly BT700");
    if (!render) { std::cerr << "render endpoint selection failed\n"; return 4; }
    std::wcout << L"Render: " << endpoint_name(render.Get()) << L"\n";

    ComPtr<IAudioClient> render_client;
    hr = render->Activate(__uuidof(IAudioClient), CLSCTX_ALL, nullptr, reinterpret_cast<void**>(render_client.GetAddressOf()));
    if (FAILED(hr)) { log_hr("render Activate", hr); return 5; }

    WAVEFORMATEX* render_format = nullptr;
    hr = render_client->GetMixFormat(&render_format);
    if (FAILED(hr)) { log_hr("render GetMixFormat", hr); return 6; }
    if (!inspect_format("render", render_format)) return 6;

    WavWriter wav;
    if (write_wav && !wav.open(output, kOutputRate)) { std::cerr << "Cannot open output\n"; CoTaskMemFree(render_format); return 2; }
    // Side file for the live transcript: left = PC audio, right = microphone, 16 kHz.
    // Lets the transcriber label who said what without separating a mixed signal.
    const std::string stem = output.size() > 4 && _stricmp(output.c_str() + output.size() - 4, ".wav") == 0
                                 ? output.substr(0, output.size() - 4) : output;
    WavWriter sources;
    const bool write_sources = want_sources && sources.open(stem + ".sources.wav", kSourcesRate);
    if (want_sources && !write_sources) std::cerr << "sources file could not be opened; continuing without it\n";
    Decimate3 render_down, mic_down;
    std::vector<float> render_16k, mic_16k, sources_block;

    SampleQueue render_queue;
    std::atomic<bool> running{true};
    CaptureArgs render_args{render_client, render_format, &render_queue, &running, true, "loopback", nullptr};
    std::cerr << "starting loopback thread\n";
    std::thread render_thread(capture_thread, render_args);

    // Microphone: the one chosen in the app (--mic-id), else the Windows default communications device.
    // Optional: if it cannot be opened the recording continues with system audio only.
    SampleQueue mic_queue;
    std::thread mic_thread;
    if (use_mic) {
        ComPtr<IMMDevice> mic;
        if (!mic_id.empty()) {
            const std::wstring wid(mic_id.begin(), mic_id.end());   // endpoint ids are ASCII
            if (FAILED(hr = enumerator->GetDevice(wid.c_str(), &mic)) || !mic) {
                log_hr("chosen microphone not available; using the Windows default", hr);
                mic.Reset();
            }
        }
        // The default communications device is the headset calls use; the plain default
        // can be a loopback input such as Stereo Mix, which would double the PC audio.
        if (!mic && FAILED(hr = enumerator->GetDefaultAudioEndpoint(eCapture, eCommunications, &mic)) &&
            FAILED(hr = enumerator->GetDefaultAudioEndpoint(eCapture, eConsole, &mic)))
            log_hr("GetDefaultAudioEndpoint capture", hr);
        ComPtr<IAudioClient> mic_client;
        WAVEFORMATEX* mic_format = nullptr;
        if (mic && SUCCEEDED(hr = mic->Activate(__uuidof(IAudioClient), CLSCTX_ALL, nullptr,
                                               reinterpret_cast<void**>(mic_client.GetAddressOf()))) &&
            SUCCEEDED(hr = mic_client->GetMixFormat(&mic_format)) && inspect_format("microphone", mic_format)) {
            std::wcout << L"Microphone: " << endpoint_name(mic.Get()) << L"\n";
            CaptureArgs mic_args{mic_client, mic_format, &mic_queue, &running, false, "microphone", nullptr};
            mic_thread = std::thread(capture_thread, mic_args);
        } else {
            log_hr("microphone unavailable; recording system audio only", hr);
            if (mic_format) CoTaskMemFree(mic_format);
        }
    }

    std::atomic<bool> stop_input{false};
    std::thread input_thread;
    if (seconds == 0 && !stop_event) input_thread = std::thread([&] { std::string ignored; std::getline(std::cin, ignored); stop_input = true; });
    const auto deadline = seconds > 0 ? std::chrono::steady_clock::now() + std::chrono::seconds(seconds) : std::chrono::steady_clock::time_point::max();

    // The wall clock (minus pauses) decides how much audio to write, so the file keeps
    // time even when a source delivers nothing (loopback sends no packets while
    // nothing is playing). Each source is a 48 kHz mono queue; a short latency
    // absorbs packet jitter, missing samples are silence, and a queue that runs
    // ahead (device clock drift) is trimmed.
    const uint64_t latency = kOutputRate * 120 / 1000;
    const size_t max_backlog = kOutputRate * 400 / 1000;
    const auto started = std::chrono::steady_clock::now();
    std::chrono::steady_clock::duration paused_total{};
    std::chrono::steady_clock::time_point pause_began{};
    bool paused = false;
    uint64_t output_frames = 0;
    std::vector<float> render_block, mic_block, stereo;
    while (std::chrono::steady_clock::now() < deadline && !stop_input.load()) {
        if (stop_event && WaitForSingleObject(stop_event, 0) == WAIT_OBJECT_0) break;
        const auto now = std::chrono::steady_clock::now();
        if (pause_event && WaitForSingleObject(pause_event, 0) == WAIT_OBJECT_0) {
            if (!paused) { paused = true; pause_began = now; }
            render_queue.clear();  // audio captured while paused is discarded
            mic_queue.clear();
            if (levels) levels[0] = levels[1] = 0.0f;
            std::this_thread::sleep_for(30ms);
            continue;
        }
        if (paused) { paused = false; paused_total += now - pause_began; }

        const double active = std::chrono::duration<double>(now - started - paused_total).count();
        const int64_t target = static_cast<int64_t>(active * kOutputRate) - static_cast<int64_t>(latency);
        if (target <= static_cast<int64_t>(output_frames)) { std::this_thread::sleep_for(10ms); continue; }
        const size_t n = static_cast<size_t>(target - static_cast<int64_t>(output_frames));

        for (SampleQueue* q : {&render_queue, &mic_queue})
            if (q->size() > n + max_backlog) q->trim_to(n + latency);
        render_block.assign(n, 0.0f);
        mic_block.assign(n, 0.0f);
        render_queue.take(render_block.data(), n);
        mic_queue.take(mic_block.data(), n);
        stereo.assign(n * 2, 0.0f);
        pedro_audio::mix_to_stereo(render_block, 1, mic_block, 1, stereo);
        if (write_sources) {
            render_down.process(render_block, render_16k);
            mic_down.process(mic_block, mic_16k);
            const size_t m = std::min(render_16k.size(), mic_16k.size());
            sources_block.resize(m * 2);
            for (size_t i = 0; i < m; ++i) {
                sources_block[2 * i] = render_16k[i];
                sources_block[2 * i + 1] = mic_16k[i];
            }
            sources.write_pcm16(pedro_audio::float_to_pcm16(sources_block));
        }
        if (write_wav && !wav.write_pcm16(pedro_audio::float_to_pcm16(stereo))) { std::cerr << "WAV write failed\n"; break; }
        output_frames += n;
        // Shared levels for the app: [0] = PC audio, [1] = microphone. Short-term RMS of
        // exactly what is being written, so silence reads as silence. The app uses them
        // for the record-button glow and to tell who is speaking.
        if (levels) {
            auto rms = [](const std::vector<float>& b) {
                double acc = 0.0;
                for (float v : b) acc += static_cast<double>(v) * v;
                return b.empty() ? 0.0f : static_cast<float>(std::sqrt(acc / static_cast<double>(b.size())));
            };
            levels[0] = 0.5f * levels[0] + 0.5f * rms(render_block);
            levels[1] = 0.5f * levels[1] + 0.5f * rms(mic_block);
        }
        std::this_thread::sleep_for(10ms);
    }

    running = false;
    render_queue.wake();
    mic_queue.wake();
    render_thread.join();
    if (mic_thread.joinable()) mic_thread.join();
    if (input_thread.joinable()) { stop_input = true; input_thread.join(); }
    if (write_wav) wav.close();
    if (write_sources) sources.close();
    if (stop_event) CloseHandle(stop_event);
    if (pause_event) CloseHandle(pause_event);
    if (levels) UnmapViewOfFile(levels);
    if (control_mapping) CloseHandle(control_mapping);
    std::cerr << "output_frames=" << output_frames << "\n";
    if (SUCCEEDED(hr)) CoUninitialize();
    return output_frames > 0 ? 0 : 7;
}
