/// vst_bridge.cpp — VST3 host bridge for UTvTU
///
/// Architecture:
///   C# P/Invoke → flat C API → VST3::Hosting::Module + PlugProvider
///
/// Key design decisions:
///   • Plugin instance = VstBridgeInstance (lives in C# VstEffect)
///   • GUI param changes → atomic ring → vst_process consumes → inputParameterChanges
///   • State persistence: component->getState/setState via MemoryStream

#include "vst_bridge.h"

// VST3 SDK
#include "public.sdk/source/vst/hosting/module.h"
#include "public.sdk/source/vst/hosting/eventlist.h"
#include "public.sdk/source/vst/hosting/processdata.h"
#include "public.sdk/source/vst/hosting/plugprovider.h"
#include "public.sdk/source/vst/hosting/hostclasses.h"
#include "public.sdk/source/vst/hosting/parameterchanges.h"
#include "public.sdk/source/common/memorystream.h"
#include "pluginterfaces/vst/ivstaudioprocessor.h"
#include "pluginterfaces/vst/ivstcomponent.h"
#include "pluginterfaces/vst/ivstprocesscontext.h"
#include "pluginterfaces/vst/vstspeaker.h"
#include "pluginterfaces/vst/ivsteditcontroller.h"
#include "pluginterfaces/vst/vsttypes.h"
#include "pluginterfaces/gui/iplugview.h"
#include "base/source/fobject.h"
#include "base/source/fstring.h"

#include <atomic>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <memory>
#include <string>
#include <vector>
#include <unordered_map>
#include <thread>
#include <cmath>
#include <limits>

#ifdef _WIN32
#  include <windows.h>
#endif

using namespace Steinberg;

// ═════════════════════════════════════════════════════════════════════
//  Error
// ═════════════════════════════════════════════════════════════════════

static thread_local char g_lastError[512];

static void setError(const char* fmt, ...) {
    va_list args; va_start(args, fmt);
    std::vsnprintf(g_lastError, sizeof(g_lastError), fmt, args);
    va_end(args);
}
extern "C" const char* vst_last_error(void) {
    return g_lastError[0] ? g_lastError : nullptr;
}

// ═════════════════════════════════════════════════════════════════════
//  Lock-free parameter queue  (GUI thread → audio thread)
// ═════════════════════════════════════════════════════════════════════

static constexpr int kMaxParams = 4096;

/// Lock-free SPSC ring buffer for GUI→audio parameter updates.
/// Single producer (GUI thread, BridgeCompHandler::performEdit),
/// single consumer (audio thread, vst_process drain).
struct ParamQueue {
    struct Entry { int id; std::atomic<float> value{-1.f}; };
    static constexpr size_t kRingSize = 2048;
    Entry ring[kRingSize] = {};
    std::atomic<size_t> writeIdx{0};  // producer cursor
    std::atomic<size_t> readIdx{0};   // consumer cursor

    void push(int id, float v) {
        size_t w = writeIdx.load(std::memory_order_relaxed);
        size_t r = readIdx.load(std::memory_order_acquire);
        // All updates in a block have offset zero. Collapse long drags even
        // while stopped. A negative value means the consumer already took it.
        if (w != r) {
            auto& last = ring[(w - 1) % kRingSize];
            if (last.id == id) {
                float old = last.value.load(std::memory_order_relaxed);
                if (old >= 0 && last.value.compare_exchange_strong(old, v)) return;
            }
        }
        if ((w - r) >= kRingSize) return;
        auto& next = ring[w % kRingSize];
        next.id = id;
        next.value.store(v, std::memory_order_relaxed);
        writeIdx.store(w + 1, std::memory_order_release);
    }
    // Drain all pending entries. O(pending), not O(kMaxParams).
    int drain(std::vector<std::pair<int,float>>& out) {
        out.clear();
        size_t r = readIdx.load(std::memory_order_relaxed);
        size_t w = writeIdx.load(std::memory_order_acquire);
        while (r != w) {
            auto& e = ring[r % kRingSize];
            out.emplace_back(e.id, e.value.exchange(-1.f));
            r++;
        }
        readIdx.store(r, std::memory_order_release);
        return (int)out.size();
    }
};

// ═════════════════════════════════════════════════════════════════════


// BridgeCompHandler — routes GUI param changes into the per-instance ParamQueue.
// This is the CRITICAL path for "GUI knob → audio changes".
struct VstBridgeInstance;

class BridgeCompHandler : public Vst::IComponentHandler,
                           public Vst::IComponentHandler2 {
public:
    VstBridgeInstance* inst = nullptr;

    // Only the controller GUI thread sends edit notifications. Never call into
    // managed code from process(), or while applying a host undo/redo.
    VstEditCallback callback = nullptr;
    bool restoring = false;
    tresult notify(int kind, int id = 0, float value = 0) {
        if (callback && !restoring) callback(kind, id, value);
        return kResultOk;
    }
    // IComponentHandler
    tresult PLUGIN_API beginEdit(Vst::ParamID) override { return notify(0); }
    tresult PLUGIN_API performEdit(Vst::ParamID id, Vst::ParamValue v) override;
    tresult PLUGIN_API endEdit(Vst::ParamID) override { return notify(2); }
    tresult PLUGIN_API restartComponent(int32 flags) override { return (flags & Vst::kParamValuesChanged) ? notify(3) : kResultOk; }
    // IComponentHandler2
    tresult PLUGIN_API setDirty(TBool dirty) override { return dirty ? notify(3) : kResultOk; }
    tresult PLUGIN_API requestOpenEditor(FIDString) override { return kResultOk; }
    tresult PLUGIN_API startGroupEdit() override { return notify(0); }
    tresult PLUGIN_API finishGroupEdit() override { return notify(2); }

    tresult PLUGIN_API queryInterface(const TUID iid, void** obj) override {
        if (!obj) return kInvalidArgument;
        // Multiple inheritance: the extension has a different vtable address.
        if (FUnknownPrivate::iidEqual(iid, Vst::IComponentHandler2::iid))
            *obj = static_cast<Vst::IComponentHandler2*>(this);
        else if (FUnknownPrivate::iidEqual(iid, Vst::IComponentHandler::iid) ||
                 FUnknownPrivate::iidEqual(iid, FUnknown::iid))
            *obj = static_cast<Vst::IComponentHandler*>(this);
        else {
            *obj = nullptr;
            return kNoInterface;
        }
        addRef();
        return kResultOk;
    }
    uint32 PLUGIN_API addRef() override { return 1000; }
    uint32 PLUGIN_API release() override { return 1000; }
};


//  Instance
// ═════════════════════════════════════════════════════════════════════

struct VstBridgeInstance {
    VST3::Hosting::Module::Ptr  module;
    IPtr<Vst::IComponent>       component;
    IPtr<Vst::IAudioProcessor>  processor;
    IPtr<Vst::IEditController>  controller;
    Vst::PlugProvider*          plugProvider = nullptr;

    bool        isActivated  = false;
    bool        isProcessing = false;
    int         processMode = Vst::kRealtime;
    Vst::HostProcessData instrument;
    std::unique_ptr<Vst::EventList> notes;
    int         numInputs    = 2;
    int         numOutputs   = 2;
    int         maxBlockSize = 4096;
    double      sampleRate   = 44100.0;
    int         paramCount   = 0;

    IPtr<IPlugView> editorView;
    bool            stateSynced = false;
    bool            editorWindowOpen = false;
    HWND            editorWindowHwnd = nullptr;   // vst_open_editor_window 的弹出窗口句柄

    // Per-instance param channel: GUI writes, audio thread reads
    ParamQueue   paramQueue;

    // Per-instance component handler (fixes global g_handler routing bug)
    BridgeCompHandler handler;

    // Temp buffers for deinterleaving
    std::vector<float> tmpCh0, tmpCh1;

    // Drain scratch (reused to avoid per-frame allocation)
    Vst::ParameterChanges inputChanges;
    std::vector<std::pair<int,float>> drainedParams;
    std::vector<std::pair<int,float>> exportParams;
};

tresult PLUGIN_API BridgeCompHandler::performEdit(Vst::ParamID id, Vst::ParamValue v) {
    if (inst) inst->paramQueue.push((int)id, (float)v);
    notify(1, (int)id, (float)v);
    return kResultOk;
}

// ═════════════════════════════════════════════════════════════════════
//  Host context
// ═════════════════════════════════════════════════════════════════════

static Vst::HostApplication g_hostApp;

class BridgePlugFrame : public IPlugFrame {
public:
    HWND parent = nullptr;
    tresult PLUGIN_API resizeView(IPlugView* v, ViewRect* r) override {
        if (v && r) {
#ifdef _WIN32
            if (parent && IsWindow(parent) && r->getWidth() > 0 && r->getHeight() > 0) {
                RECT rect {0, 0, r->getWidth(), r->getHeight()};
                AdjustWindowRectEx(&rect, (DWORD)GetWindowLongPtrW(parent, GWL_STYLE), FALSE,
                                   (DWORD)GetWindowLongPtrW(parent, GWL_EXSTYLE));
                SetWindowPos(parent, nullptr, 0, 0, rect.right - rect.left, rect.bottom - rect.top,
                             SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE);
            }
#endif
            v->onSize(r); return kResultOk;
        }
        return kInvalidArgument;
    }
    tresult PLUGIN_API queryInterface(const TUID iid, void** obj) override {
        if (FUnknownPrivate::iidEqual(iid, IPlugFrame::iid) ||
            FUnknownPrivate::iidEqual(iid, FUnknown::iid))
            { *obj = this; addRef(); return kResultTrue; }
        return kNoInterface;
    }
    uint32 PLUGIN_API addRef() override { return 1000; }
    uint32 PLUGIN_API release() override { return 1000; }
};
// Fixes: global g_handler caused param changes from plugin A to be routed to
// plugin B's queue when multiple editors were open simultaneously.

// ═════════════════════════════════════════════════════════════════════
//  State helpers
// ═════════════════════════════════════════════════════════════════════

static void syncComponentToController(VstBridgeInstance* inst) {
    if (!inst || !inst->component || !inst->controller || inst->stateSynced) return;
    MemoryStream ms;
    if (inst->component->getState(&ms) == kResultOk) {
        ms.seek(0, IBStream::kIBSeekSet, nullptr);
        inst->controller->setComponentState(&ms);
        inst->stateSynced = true;
    }
}

// ═════════════════════════════════════════════════════════════════════
//  Load / Unload
// ═════════════════════════════════════════════════════════════════════

extern "C" VstBridgeInstance* vst_load(const wchar_t* bundlePath) {
    return vst_load_class(bundlePath, nullptr);
}

extern "C" VstBridgeInstance* vst_load_class(const wchar_t* bundlePath, const char* cid) {
    g_lastError[0] = '\0';
    if (!bundlePath || !bundlePath[0]) { setError("null path"); return nullptr; }

    // B5: convert wide path (C# LPWStr) to UTF-8 for VST3 SDK
    std::wstring wpath(bundlePath);
    std::string path;
    {   int len = WideCharToMultiByte(CP_UTF8, 0, wpath.c_str(), -1, nullptr, 0, nullptr, nullptr);
        path.resize(len - 1);
        WideCharToMultiByte(CP_UTF8, 0, wpath.c_str(), -1, &path[0], len, nullptr, nullptr);
    }

    auto* inst = new (std::nothrow) VstBridgeInstance();
    if (!inst) { setError("oom"); return nullptr; }

    // 1. Module
    std::string err;
    inst->module = VST3::Hosting::Module::create(path, err);
    if (!inst->module) { setError("module: %s", err.c_str()); delete inst; return nullptr; }

    // 2. Context
    Vst::PluginContextFactory::instance().setPluginContext(&g_hostApp);
    auto& factory = inst->module->getFactory();
    factory.setHostContext(&g_hostApp);

    // 3. Find Audio Module Class
    VST3::Hosting::ClassInfo effCls;
    bool found = false;
    for (const auto& ci : factory.classInfos()) {
        if (ci.category() == "Audio Module Class" && (!cid || _stricmp(cid, ci.ID().toString().c_str()) == 0)) { effCls = ci; found = true; break; }
    }
    if (!found) { setError("no Audio Module Class"); delete inst; return nullptr; }

    // 4. PlugProvider (heap: lives until vst_unload)
    auto* provider = new Vst::PlugProvider(factory, effCls, true);
    if (!provider->initialize()) {
        setError("PlugProvider::initialize failed");
        delete provider; delete inst; return nullptr;
    }
    inst->plugProvider = provider;
    inst->component  = provider->getComponentPtr();
    inst->controller = provider->getControllerPtr();
    if (!inst->component || !inst->controller) {
        setError("null component/controller"); delete inst; return nullptr;
    }

    // 5. Processor
    inst->processor = FUnknownPtr<Vst::IAudioProcessor>(inst->component.get());
    if (!inst->processor) { setError("no IAudioProcessor"); delete inst; return nullptr; }

    // 6. Wire up per-instance handler (each instance has its own queue)
    inst->handler.inst = inst;
    inst->controller->setComponentHandler(&inst->handler);

    // 7. Params
    inst->paramCount = inst->controller->getParameterCount();
    if (inst->paramCount < 0) inst->paramCount = 0;
    inst->drainedParams.reserve(ParamQueue::kRingSize);
    inst->inputChanges.setMaxParameters(std::min<int>(inst->paramCount, ParamQueue::kRingSize));

    return inst;
}

extern "C" void vst_unload(VstBridgeInstance* inst) {
    if (!inst) return;
    if (inst->isProcessing && inst->processor) inst->processor->setProcessing(false);
    if (inst->isActivated && inst->component)
        inst->component->setActive(false);
    vst_close_editor(inst);
    inst->controller = nullptr;
    inst->processor  = nullptr;
    inst->component  = nullptr;
    inst->editorView = nullptr;
    if (inst->plugProvider) { delete inst->plugProvider; inst->plugProvider = nullptr; }
    inst->module.reset();
    delete inst;
}

// ═════════════════════════════════════════════════════════════════════
//  Setup / Activate
// ═════════════════════════════════════════════════════════════════════

extern "C" int vst_setup(VstBridgeInstance* inst, double sr, int maxBlock) {
    if (!inst || !inst->processor || !inst->component) return -1;
    if (!std::isfinite(sr) || sr <= 0 || maxBlock <= 0) return -1;
    g_lastError[0] = '\0';
    inst->sampleRate = sr; inst->maxBlockSize = maxBlock;

    Vst::ProcessSetup ps {};
    ps.processMode = inst->processMode; ps.symbolicSampleSize = Vst::kSample32;
    ps.maxSamplesPerBlock = maxBlock; ps.sampleRate = sr;
    tresult r = inst->processor->setupProcessing(ps);
    if (r != kResultOk && r != kResultTrue) {
        setError("setupProcessing 0x%08X", r); return -1;
    }

    inst->numInputs = inst->numOutputs = 0;
    for (int dir : {Vst::kInput, Vst::kOutput}) {
        int n = inst->component->getBusCount(Vst::kAudio, dir);
        for (int i = 0; i < n; ++i) {
            Vst::BusInfo bi {};
            if (inst->component->getBusInfo(Vst::kAudio, dir, i, bi) == kResultOk
                && bi.busType == Vst::kMain) {
                inst->component->activateBus(Vst::kAudio, dir, i, true);
                (dir == Vst::kInput ? inst->numInputs : inst->numOutputs) += bi.channelCount;
            }
        }
    }

    inst->tmpCh0.resize(maxBlock); inst->tmpCh1.resize(maxBlock);
    return 0;
}

extern "C" int vst_activate(VstBridgeInstance* inst, int enable) {
    if (!inst || !inst->component) return -1;
    g_lastError[0] = '\0';
    if (!enable && inst->isProcessing) {
        inst->processor->setProcessing(false);
        inst->isProcessing = false;
    }
    tresult r = inst->component->setActive(enable != 0);
    if (r != kResultOk && r != kResultTrue) {
        setError("setActive(%d) 0x%08X", enable, r); return -1;
    }
    inst->isActivated = (enable != 0);
    return 0;
}


// B6: SEH-safe wrapper — must be in its own function (no local objects with dtors)
// so the compiler allows __try/__except.
static tresult call_process_safe(VstBridgeInstance* inst, Vst::ProcessData& pd) {
#ifdef _WIN32
    __try {
        return inst->processor->process(pd);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        setError("vst_process: plugin crashed (SEH)");
        inst->isActivated = false;
        return kResultFalse;
    }
#else
    return inst->processor->process(pd);
#endif
}
// ═════════════════════════════════════════════════════════════════════
//  Audio Processing  (with param queue consumption)
// ═════════════════════════════════════════════════════════════════════

extern "C" int vst_bus_channels(VstBridgeInstance* inst, int media, int direction, int index) {
    if (!inst || !inst->component || media < 0 || media > 1 || direction < 0 || direction > 1) return -1;
    if (index < 0) return inst->component->getBusCount(media, direction);
    Vst::BusInfo info {};
    return inst->component->getBusInfo(media, direction, index, info) == kResultOk ? info.channelCount : -1;
}

extern "C" int vst_setup_instrument(VstBridgeInstance* inst, double sr, int block, int offline) {
    if (!inst || inst->isActivated || !inst->component) return -1;
    inst->processMode = offline ? Vst::kOffline : Vst::kRealtime;
    if (vst_setup(inst, sr, block) != 0) return -1;
    auto& component = *inst->component;
    int buses = component.getBusCount(Vst::kEvent, Vst::kInput);
    if (buses <= 0 || inst->numOutputs <= 0) { setError("Expected event input and audio output"); return -1; }
    for (int i = 0; i < buses; ++i)
        if (component.activateBus(Vst::kEvent, Vst::kInput, i, true) != kResultOk) return -1;
    if (!inst->instrument.prepare(component, block, Vst::kSample32)) return -1;
    inst->notes = std::make_unique<Vst::EventList>(4096);
    return 0;
}

// Effects and instruments both receive controller changes at the next block boundary.
// The queue has one consumer, always on the audio processing side.
static Vst::ParameterChanges* drainParameters(VstBridgeInstance* inst) {
    auto& inputChanges = inst->inputChanges;
    inputChanges.clearQueue();
    inst->paramQueue.drain(inst->drainedParams);
    auto append = [&](int pid, float value) {
        int32 idx = 0;
        if (auto* queue = inputChanges.addParameterData((Vst::ParamID)pid, idx)) {
            int32 point = 0;
            queue->addPoint(0, (Vst::ParamValue)value, point);
        }
    };
    for (auto& [pid, value] : inst->drainedParams) append(pid, value);
    for (auto& [pid, value] : inst->exportParams) append(pid, value);
    inst->exportParams.clear();
    return &inputChanges;
}

// Instrument source: feed silent auxiliary inputs and return the first output bus in stereo.
static int renderNotes(VstBridgeInstance* inst, const VstNoteEvent* events, int count,
        float* stereo, int frames, Vst::ProcessContext& ctx) {
    if (!inst || !inst->isActivated || !inst->notes || !stereo || frames <= 0 ||
        frames > inst->maxBlockSize || count < 0 || count > 4096 || (count && !events)) return -1;
    auto& pd = inst->instrument;
    if (!pd.numOutputs || !pd.outputs[0].numChannels) return -1;
    inst->notes->clear();
    for (int i = 0; i < count; i++) {
        auto& n = events[i];
        if (n.offset < 0 || n.offset >= frames || n.key < 0 || n.key > 127 ||
            n.channel < 0 || n.channel > 15 || n.bus < 0 ||
            n.bus >= inst->component->getBusCount(Vst::kEvent, Vst::kInput)) return -1;
        Vst::Event e {};
        e.busIndex = n.bus; e.sampleOffset = n.offset;
        if (ctx.state & Vst::ProcessContext::kProjectTimeMusicValid)
            e.ppqPosition = ctx.projectTimeMusic + n.offset * ctx.tempo / (60.0 * ctx.sampleRate);
        if (n.on) {
            e.type = Vst::Event::kNoteOnEvent;
            e.noteOn.channel = n.channel; e.noteOn.pitch = n.key;
            e.noteOn.noteId = n.id; e.noteOn.velocity = n.velocity;
        } else {
            e.type = Vst::Event::kNoteOffEvent;
            e.noteOff.channel = n.channel; e.noteOff.pitch = n.key;
            e.noteOff.noteId = n.id; e.noteOff.velocity = n.velocity;
        }
        if (inst->notes->addEvent(e) != kResultOk) return -1;
    }
    for (int dir = 0; dir < 2; ++dir) {
        for (int i = 0; i < (dir ? pd.numOutputs : pd.numInputs); ++i) {
            auto& b = (dir ? pd.outputs : pd.inputs)[i];
            b.silenceFlags = dir ? 0 : ~uint64(0);
            for (int c = 0; c < b.numChannels; ++c) std::fill_n(b.channelBuffers32[c], frames, 0.f);
        }
    }
    if (!inst->isProcessing) {
        auto r = inst->processor->setProcessing(true);
        if (r != kResultOk && r != kNotImplemented) return -1;
        inst->isProcessing = true;
    }
    pd.inputParameterChanges = drainParameters(inst);
    pd.processContext = &ctx; pd.inputEvents = inst->notes.get();
    pd.processMode = inst->processMode; pd.numSamples = frames;
    auto result = call_process_safe(inst,pd);
    pd.processContext = nullptr;
    pd.inputParameterChanges = nullptr;
    if (result != kResultOk) return -1;
    auto& main = pd.outputs[0];
    for (int i=0; i<frames; ++i) {
        stereo[i*2] = main.channelBuffers32[0][i];
        stereo[i*2+1] = main.channelBuffers32[main.numChannels > 1 ? 1 : 0][i];
    }
    return 0;
}

extern "C" int vst_render_notes(VstBridgeInstance* inst, const VstNoteEvent* events, int count,
        float* stereo, int frames, long long position) {
    if (!inst) return -1;
    Vst::ProcessContext ctx {};
    ctx.sampleRate = inst->sampleRate; ctx.projectTimeSamples = position;
    ctx.state = Vst::ProcessContext::kPlaying;
    return renderNotes(inst, events, count, stereo, frames, ctx);
}

static int process_audio(VstBridgeInstance* inst, float* buffer, int frames, Vst::ProcessContext* context) {
    if (!inst || !inst->processor || !inst->isActivated || frames < 0 || !buffer) return -1;
    if (!inst->isProcessing) {
        tresult r = inst->processor->setProcessing(true);
        if (r != kResultOk && r != kNotImplemented) { setError("setProcessing failed"); return -1; }
        inst->isProcessing = true;
    }
    int nf = frames > inst->maxBlockSize ? inst->maxBlockSize : frames;

    // Deinterleave
    float* ch0 = inst->tmpCh0.data();
    float* ch1 = inst->tmpCh1.data();
    for (int i = 0; i < nf; ++i) { ch0[i] = buffer[i*2]; ch1[i] = buffer[i*2+1]; }

    float* inCh[2]  = { ch0, ch1 };
    float* outCh[2] = { ch0, ch1 };

    Vst::AudioBusBuffers ib {}, ob {};
    ib.numChannels = 2; ib.channelBuffers32 = inCh;
    ob.numChannels = 2; ob.channelBuffers32 = outCh;

    Vst::ProcessData pd {};
    pd.processMode = inst->processMode; pd.symbolicSampleSize = Vst::kSample32;
    pd.numSamples = nf; pd.numInputs = 1; pd.numOutputs = 1;
    pd.inputs = &ib; pd.outputs = &ob;
    pd.inputParameterChanges = drainParameters(inst);
    pd.processContext = context;

    auto result = call_process_safe(inst, pd);
    if (!inst->isActivated || result != kResultOk) {
        setError("Plugin failed during process"); return -1;
    }

    // Re-interleave
    for (int i = 0; i < nf; ++i) { buffer[i*2] = ch0[i]; buffer[i*2+1] = ch1[i]; }
    return 0;
}

extern "C" void vst_process(VstBridgeInstance* inst, float* buffer, int frames) {
    process_audio(inst, buffer, frames, nullptr);
}

extern "C" int vst_setup_export(VstBridgeInstance* inst, double sr, int block, int offline) {
    if (!inst || !inst->processor || inst->isActivated) return -1;
    inst->processMode = offline ? Vst::kOffline : Vst::kRealtime;
    Vst::SpeakerArrangement stereo = Vst::SpeakerArr::kStereo;
    inst->processor->setBusArrangements(&stereo, 1, &stereo, 1);
    if (vst_setup(inst, sr, block) != 0) return -1;
    if (inst->numInputs != 2 || inst->numOutputs != 2) {
        setError("Export requires a stereo effect bus"); return -1;
    }
    return 0;
}

static bool fillClock(Vst::ProcessContext& context, VstBridgeInstance* inst, int frames,
    long long position, double quarters, double tempo, int numerator, int denominator) {
    if (!inst || frames > inst->maxBlockSize || !std::isfinite(quarters) || !std::isfinite(tempo)
        || tempo <= 0 || numerator <= 0 || denominator <= 0) return false;
    context.state = Vst::ProcessContext::kPlaying | Vst::ProcessContext::kContTimeValid
        | Vst::ProcessContext::kProjectTimeMusicValid | Vst::ProcessContext::kTempoValid
        | Vst::ProcessContext::kTimeSigValid;
    context.sampleRate = inst->sampleRate;
    context.projectTimeSamples = context.continousTimeSamples = position;
    context.projectTimeMusic = quarters;
    context.tempo = tempo;
    context.timeSigNumerator = numerator;
    context.timeSigDenominator = denominator;
    return true;
}

extern "C" int vst_render_notes_context(VstBridgeInstance* inst, const VstNoteEvent* events,
    int count, float* stereo, int frames, long long position, double quarters, double tempo,
    int numerator, int denominator) {
    Vst::ProcessContext context {};
    if (!fillClock(context, inst, frames, position, quarters, tempo, numerator, denominator)) return -1;
    return renderNotes(inst, events, count, stereo, frames, context);
}

extern "C" int vst_process_export(VstBridgeInstance* inst, float* buffer, int frames,
    long long position, double quarters, double tempo, int numerator, int denominator) {
    Vst::ProcessContext context {};
    if (!fillClock(context, inst, frames, position, quarters, tempo, numerator, denominator)) return -1;
    return process_audio(inst, buffer, frames, &context);
}

extern "C" int vst_get_latency_samples(VstBridgeInstance* inst) {
    if (!inst || !inst->processor) return -1;
    auto latency = inst->processor->getLatencySamples();
    return latency <= (uint32)std::numeric_limits<int>::max() ? (int)latency : -1;
}

extern "C" int vst_get_export_parameter(VstBridgeInstance* inst, int index, int* id, float* value) {
    if (!inst || !inst->controller || !id || !value) return -1;
    Vst::ParameterInfo info {};
    if (inst->controller->getParameterInfo(index, info) != kResultOk) return -1;
    if (info.flags & Vst::ParameterInfo::kIsReadOnly) return 1;
    *id = (int)info.id;
    *value = (float)inst->controller->getParamNormalized(info.id);
    return 0;
}

extern "C" int vst_set_export_parameter(VstBridgeInstance* inst, int id, float value) {
    if (!inst || !inst->controller || !std::isfinite(value)) return -1;
    if (inst->controller->setParamNormalized((Vst::ParamID)id, value) != kResultOk) return -1;
    // Unlike the bounded realtime queue, this one-time restore cannot drop large parameter sets.
    inst->exportParams.emplace_back(id, value);
    return 0;
}

extern "C" void vst_reset(VstBridgeInstance* inst) {
    if (!inst || !inst->component) return;
    bool was = inst->isActivated;
    if (was) vst_activate(inst, false);
    Vst::ProcessSetup ps {};
    ps.processMode = inst->processMode; ps.symbolicSampleSize = Vst::kSample32;
    ps.maxSamplesPerBlock = inst->maxBlockSize; ps.sampleRate = inst->sampleRate;
    inst->processor->setupProcessing(ps);
    if (was) vst_activate(inst, true);
}

// ═════════════════════════════════════════════════════════════════════
//  Parameters
// ═════════════════════════════════════════════════════════════════════

extern "C" int vst_get_num_params(VstBridgeInstance* inst) {
    return inst ? inst->paramCount : 0;
}
extern "C" float vst_get_param(VstBridgeInstance* inst, int pid) {
    if (!inst || !inst->controller || pid < 0 || pid >= inst->paramCount) return 0.f;
    return inst->controller->getParamNormalized((Vst::ParamID)pid);
}
extern "C" void vst_watch_edits(VstBridgeInstance* inst, VstEditCallback callback) {
    if (inst) inst->handler.callback = callback;
}
extern "C" void vst_set_param(VstBridgeInstance* inst, int pid, float v) {
    // ParamID is an opaque uint32, not an index into getParameterInfo.
    if (!inst || !inst->controller || !(v >= 0 && v <= 1)) return;
    inst->handler.restoring = true;
    if (inst->controller->setParamNormalized((Vst::ParamID)pid, v) == kResultOk) {
        inst->stateSynced = true;
        inst->paramQueue.push(pid, v);
    }
    inst->handler.restoring = false;
}
extern "C" const char* vst_get_param_name(VstBridgeInstance* inst, int pid) {
    static thread_local char nb[128]; nb[0] = '\0';
    if (!inst || !inst->controller || pid < 0 || pid >= inst->paramCount) return nb;
    Vst::ParameterInfo pi {};
    if (inst->controller->getParameterInfo((Vst::ParamID)pid, pi) == kResultOk)
        String(pi.title).copyTo8(nb, 0, 127);
    return nb;
}
extern "C" int vst_get_num_inputs(VstBridgeInstance* inst) {
    return inst ? inst->numInputs : 0;
}
extern "C" int vst_get_num_outputs(VstBridgeInstance* inst) {
    return inst ? inst->numOutputs : 0;
}

// ═════════════════════════════════════════════════════════════════════
//  State persistence  (getState / setState)
// ═════════════════════════════════════════════════════════════════════

extern "C" int vst_save_state(VstBridgeInstance* inst, char* outBuf, int* ioSize) {
    if (!inst || !inst->component || !outBuf || !ioSize) return -1;
    g_lastError[0] = '\0';

    MemoryStream ms;
    if (inst->component->getState(&ms) != kResultOk) {
        setError("getState failed"); return -1;
    }
    TSize sz = ms.getSize();
    if (*ioSize < (int)sz) {
        setError("buffer too small: need %d, have %d", (int)sz, *ioSize);
        *ioSize = (int)sz;
        return -2; // caller should resize and retry
    }
    ms.seek(0, IBStream::kIBSeekSet, nullptr);
    int32 read = 0;
    ms.read(outBuf, (int32)sz, &read);
    *ioSize = read;
    return 0;
}

extern "C" int vst_restore_state(VstBridgeInstance* inst, const char* data, int size) {
    if (!inst || !inst->component || !data || size <= 0) return -1;
    g_lastError[0] = '\0';

    // MemoryStream with data constructor takes non-const void*
    // but setState only reads, so cast is safe.
    MemoryStream ms((void*)data, (TSize)size);
    if (inst->component->setState(&ms) != kResultOk) {
        setError("setState failed"); return -1;
    }
    // Re-sync to controller after restoring processor state
    inst->stateSynced = false;
    syncComponentToController(inst);
    return 0;
}

// ═════════════════════════════════════════════════════════════════════
//  Editor (low-level)
// ═════════════════════════════════════════════════════════════════════

extern "C" void* vst_open_editor(VstBridgeInstance* inst, void* parentHwnd) {
    if (!inst || !inst->controller) return nullptr;
    g_lastError[0] = '\0';
    syncComponentToController(inst);
    auto* v = inst->controller->createView(Vst::ViewType::kEditor);
    if (!v) { setError("createView null"); return nullptr; }
    inst->editorView = owned(v);
#ifdef _WIN32
    if (inst->editorView->isPlatformTypeSupported(kPlatformTypeHWND) != kResultTrue) {
        setError("no HWND"); inst->editorView = nullptr; return nullptr;
    }
    static BridgePlugFrame s_frame;
    inst->editorView->setFrame(&s_frame);
    if (inst->editorView->attached(parentHwnd, kPlatformTypeHWND) != kResultTrue) {
        setError("attach fail"); inst->editorView = nullptr; return nullptr;
    }
    ViewRect vr {};
    if (inst->editorView->getSize(&vr) == kResultTrue) {
        if (vr.getWidth() == 0 || vr.getHeight() == 0) vr = ViewRect(0,0,400,300);
        inst->editorView->onSize(&vr);
    }
#endif
    return inst->editorView.get();
}

extern "C" void vst_close_editor(VstBridgeInstance* inst) {
    if (!inst) return;
    // 关闭自托管弹出窗口（vst_open_editor_window 创建，独立窗口线程）。
    // 此前从不关闭——vst_unload 释放 inst 后窗口线程访问悬空内存 → use-after-free 崩溃
    //（复现：打开 VST 原生 GUI 后再次打开项目）。SendMessageW 同步等待窗口线程
    // 处理完 WM_CLOSE（→DestroyWindow→PostQuitMessage→消息循环退出），
    // WM_NCDESTROY 在 inst 释放前把 editorWindowOpen 置 false。
    if (inst->editorWindowOpen) {
        // 窗口线程化后：初始化（attached 等）在窗口线程进行——此处等待 hwnd
        // 就绪（最长 5s），防"初始化中卸载"的 use-after-free 竞态
        for (int i = 0; i < 50 && inst->editorWindowHwnd == nullptr; i++) Sleep(100);
        if (inst->editorWindowHwnd) {
            HWND hwnd = inst->editorWindowHwnd;
            inst->editorWindowHwnd = nullptr;
            SendMessageW(hwnd, WM_CLOSE, 0, 0);
        }
    }
    if (inst->editorView) {
        inst->editorView->setFrame(nullptr);
        inst->editorView->removed();
        inst->editorView = nullptr;
    }
}

// ═════════════════════════════════════════════════════════════════════
//  Self-hosted Win32 popup editor
// ═════════════════════════════════════════════════════════════════════

#ifdef _WIN32

struct EditorWinState {
    VstBridgeInstance* inst;
    HWND hwnd;
    IPtr<IPlugView> plugView;
    BridgePlugFrame plugFrame;
    HWND owner = nullptr;
    HWINEVENTHOOK ownerHook = nullptr;
    bool attached = false;
};

// Hooks and editor windows are managed on the shared VST STA only. Cross-thread
// owners do not reliably destroy their owned windows; enqueue close without
// making the application's UI thread wait for plugin teardown.
static std::unordered_map<HWINEVENTHOOK, HWND> s_ownerHooks;

static void CALLBACK OwnerEvent(HWINEVENTHOOK hook, DWORD, HWND owner, LONG object, LONG child, DWORD, DWORD) {
    if (object != OBJID_WINDOW || child != CHILDID_SELF) return;
    const auto found = s_ownerHooks.find(hook);
    if (found == s_ownerHooks.end()) return;
    auto* state = reinterpret_cast<EditorWinState*>(GetWindowLongPtrW(found->second, GWLP_USERDATA));
    if (state && state->owner == owner) PostMessageW(state->hwnd, WM_CLOSE, 0, 0);
}

static bool WatchOwner(EditorWinState* state, HWND owner) {
    if (state->owner == owner) return !owner || state->ownerHook;
    if (state->ownerHook) {
        s_ownerHooks.erase(state->ownerHook);
        UnhookWinEvent(state->ownerHook);
        state->ownerHook = nullptr;
    }
    state->owner = owner;
    if (owner) {
        const DWORD ownerThread = GetWindowThreadProcessId(owner, nullptr);
        state->ownerHook = SetWinEventHook(EVENT_OBJECT_DESTROY, EVENT_OBJECT_DESTROY,
            nullptr, OwnerEvent, GetCurrentProcessId(), ownerThread, WINEVENT_OUTOFCONTEXT);
        if (state->ownerHook) s_ownerHooks.emplace(state->ownerHook, state->hwnd);
    }
    return !owner || state->ownerHook;
}

static LRESULT CALLBACK EditorWndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp) {
    auto* s = reinterpret_cast<EditorWinState*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
    switch (msg) {
    case WM_CREATE:
        SetWindowLongPtrW(hwnd, GWLP_USERDATA,
            (LONG_PTR)((CREATESTRUCTW*)lp)->lpCreateParams);
        return 0;
    case WM_ERASEBKGND: return TRUE;
    case WM_PAINT: { PAINTSTRUCT ps; BeginPaint(hwnd, &ps); EndPaint(hwnd, &ps); return 0; }
    case WM_CLOSE:
        DestroyWindow(hwnd);
        return 0;
    case WM_DESTROY:
        // Owner destruction can bypass WM_CLOSE; detach on every destruction path.
        if (s && s->plugView) {
            s->plugView->setFrame(nullptr);
            if (s->attached) s->plugView->removed();
            s->plugView = nullptr;
        }
        return 0;  // The shared host thread outlives individual editor windows.
    case WM_NCDESTROY:
        if (s) WatchOwner(s, nullptr);
        if (s && s->inst) {
            s->inst->editorWindowOpen = false;
            s->inst->editorWindowHwnd = nullptr;
        }
        delete s; return 0;
    }
    return DefWindowProcW(hwnd, msg, wp, lp);
}

extern "C" int vst_open_editor_window(VstBridgeInstance* inst) {
    return vst_open_editor_window_owned(inst, nullptr);
}

extern "C" int vst_open_editor_window_owned(VstBridgeInstance* inst, void* ownerHwnd) {
    g_lastError[0] = '\0';
    if (!inst || !inst->controller) { setError("no controller"); return 0; }
    HWND owner = static_cast<HWND>(ownerHwnd);
    if (owner) {
        DWORD processId = 0;
        GetWindowThreadProcessId(owner, &processId);
        if (!IsWindow(owner) || processId != GetCurrentProcessId() || GetAncestor(owner, GA_ROOT) != owner) {
            setError("invalid editor owner"); return 0;
        }
    }
    if (inst->editorWindowOpen && IsWindow(inst->editorWindowHwnd)) {
        if (owner) {
            SetWindowLongPtrW(inst->editorWindowHwnd, GWLP_HWNDPARENT, reinterpret_cast<LONG_PTR>(owner));
            auto* state = reinterpret_cast<EditorWinState*>(GetWindowLongPtrW(inst->editorWindowHwnd, GWLP_USERDATA));
            if (state && !WatchOwner(state, owner)) {
                setError("cannot watch editor owner"); DestroyWindow(inst->editorWindowHwnd); return 0;
            }
        }
        ShowWindow(inst->editorWindowHwnd, IsIconic(inst->editorWindowHwnd) ? SW_RESTORE : SW_SHOW);
        SetForegroundWindow(inst->editorWindowHwnd);
        return 1;
    }

    // Keep createView/attached and window messages on the shared VST STA.
    // The Avalonia window is only the native owner; plugin calls stay off its UI thread.
    if (!inst->isActivated && vst_activate(inst, 1) != 0) { setError("activate fail"); return 0; }
    syncComponentToController(inst);

    auto* view = inst->controller->createView(Vst::ViewType::kEditor);
    if (!view) { setError("createView null"); return 0; }
    IPtr<IPlugView> pv = owned(view);

    if (pv->isPlatformTypeSupported(kPlatformTypeHWND) != kResultTrue) { setError("no HWND"); return 0; }

    ViewRect vr {};
    if (pv->getSize(&vr) != kResultTrue) { setError("getSize fail"); return 0; }
    int w = vr.getWidth() > 0 ? vr.getWidth() : 500;
    int h = vr.getHeight() > 0 ? vr.getHeight() : 400;

    static bool s_reg = false;
    if (!s_reg) {
        WNDCLASSEXW wc {}; wc.cbSize = sizeof(wc);
        wc.lpfnWndProc = EditorWndProc; wc.hInstance = GetModuleHandleW(nullptr);
        wc.hCursor = LoadCursorW(nullptr, IDC_ARROW);
        wc.lpszClassName = L"OUVstEditor"; RegisterClassExW(&wc); s_reg = true;
    }

    auto* st = new EditorWinState{inst, nullptr, pv, {}};
    DWORD style = WS_OVERLAPPEDWINDOW | WS_CLIPCHILDREN | WS_CLIPSIBLINGS;
    RECT rect = {0,0,w,h}; AdjustWindowRect(&rect, style, FALSE);
    HWND hwnd = CreateWindowExW(0, L"OUVstEditor", L"VST Editor", style,
        CW_USEDEFAULT, CW_USEDEFAULT, rect.right-rect.left, rect.bottom-rect.top,
        owner, nullptr, GetModuleHandleW(nullptr), st);
    if (!hwnd) { delete st; setError("CreateWindow %lu", GetLastError()); return 0; }
    st->hwnd = hwnd;
    if (!WatchOwner(st, owner)) {
        setError("cannot watch editor owner"); DestroyWindow(hwnd); return 0;
    }
    st->plugFrame.parent = hwnd;
    inst->editorWindowHwnd = hwnd;   // vst_close_editor 用它关闭窗口

    pv->setFrame(&st->plugFrame);
    if (pv->attached((void*)hwnd, kPlatformTypeHWND) != kResultTrue) {
        setError("attach fail"); pv->setFrame(nullptr); DestroyWindow(hwnd);
        inst->editorWindowHwnd = nullptr; return 0;
    }
    st->attached = true;

    ViewRect vr2 {};
    if (pv->getSize(&vr2) == kResultTrue && (vr2.getWidth() != w || vr2.getHeight() != h))
        st->plugFrame.resizeView(pv, &vr2);
    inst->editorWindowOpen = true;
    ShowWindow(hwnd, SW_SHOW); UpdateWindow(hwnd);
    // 窗口消息由宿主的 VST 专用线程消息泵处理（本函数调用线程 = controller
    // 创建线程 = 消息泵线程：createView/attached 的线程敏感检查通过，
    // 插件 PostMessage 等待的消息由同一线程泵出，无死锁）。
    return 1;
}
#else
extern "C" int vst_open_editor_window(VstBridgeInstance*) { setError("non-Windows"); return 0; }
extern "C" int vst_open_editor_window_owned(VstBridgeInstance*, void*) { setError("non-Windows"); return 0; }
#endif

// ═════════════════════════════════════════════════════════════════════
//  Probe
// ═════════════════════════════════════════════════════════════════════

static void ja(std::string& j, const char* k, const std::string& v) {
    if (j.size()>1) j+=','; j+='"'; j+=k; j+="\":\""; for (char c:v){if(c=='"'||c=='\\')j+='\\'; j+=c;} j+='"';
}
static void jo(std::string& j, const char* k) { if(j.size()>1)j+=','; j+='"'; j+=k; j+="\":["; }
static void jc(std::string& j) { j+=']'; }

extern "C" int vst_probe(const wchar_t* path, char* jsonBuf, int jsonBufSize) {
    g_lastError[0] = '\0';
    if (!path || !jsonBuf || jsonBufSize <= 0) return -1;
    jsonBuf[0] = '\0';
    // B5: convert wide path to UTF-8
    std::wstring wpath(path);
    std::string u8path;
    {   int len = WideCharToMultiByte(CP_UTF8, 0, wpath.c_str(), -1, nullptr, 0, nullptr, nullptr);
        u8path.resize(len - 1);
        WideCharToMultiByte(CP_UTF8, 0, wpath.c_str(), -1, &u8path[0], len, nullptr, nullptr);
    }
    std::string err;
    auto mod = VST3::Hosting::Module::create(u8path, err);
    if (!mod) { setError("%s", err.c_str()); return -1; }
    auto& f = mod->getFactory();
    std::string j = "{"; ja(j, "path", u8path); ja(j, "name", mod->getName()); ja(j, "vendor", "");
    j += ",\"classCount\":"; int cc = 0;
    for (const auto& c : f.classInfos()) if (c.category() == "Audio Module Class") cc++;
    j += std::to_string(cc); jo(j, "classes"); int idx = 0;
    for (const auto& c : f.classInfos()) {
        if (c.category() != "Audio Module Class") continue;
        if (idx++) j+=','; std::string cj="{";
        ja(cj, "cid", c.ID().toString()); ja(cj, "name", c.name());
        ja(cj, "category", c.category()); ja(cj, "vendor", c.vendor());
        auto& s = c.subCategories(); jo(cj, "subs");
        for (size_t si = 0; si < s.size(); ++si) {
            if (si) cj+=','; cj+='"'; for (char ch:s[si]){if(ch=='"'||ch=='\\')cj+='\\'; cj+=ch;} cj+='"';
        }
        jc(cj); cj+='}'; j+=cj;
    }
    jc(j); j+='}';
    int len = (int)j.size(); if (len >= jsonBufSize) len = jsonBufSize-1;
    std::memcpy(jsonBuf, j.c_str(), len); jsonBuf[len] = '\0';
    return 0;
}

#ifdef _WIN32
BOOL WINAPI DllMain(HINSTANCE, DWORD r, LPVOID) { return TRUE; (void)r; }
#endif
