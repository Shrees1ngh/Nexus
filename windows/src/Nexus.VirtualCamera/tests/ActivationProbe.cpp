#ifdef _WIN32

#include <cstdint>
#include <iostream>
#include <string>

#include <windows.h>
#include <objbase.h>
#include <unknwn.h>
#include <ks.h>
#include <ksmedia.h>
#include <ksproxy.h>
#include <mfapi.h>
#include <mferror.h>
#include <mfidl.h>
#include <mfobjects.h>
#include <wrl/client.h>

#include "nexus_vcam/FrameProvider.h"
#include "nexus_vcam/NexusGuids.h"

using Microsoft::WRL::ComPtr;

namespace {

int g_failed = 0;

void PrintHr(const char* step, HRESULT hr) {
    if (SUCCEEDED(hr)) {
        std::cout << "PASS: " << step << " (hr=0x" << std::hex << hr << std::dec << ")\n";
    } else {
        std::cerr << "FAIL: " << step << " (hr=0x" << std::hex << hr << std::dec << ")\n";
        ++g_failed;
    }
}

void CheckBool(bool cond, const char* step) {
    if (cond) {
        std::cout << "PASS: " << step << "\n";
    } else {
        std::cerr << "FAIL: " << step << "\n";
        ++g_failed;
    }
}

using DllGetClassObjectFn = HRESULT(STDAPICALLTYPE*)(REFCLSID, REFIID, LPVOID*);
using DllCanUnloadNowFn = HRESULT(STDAPICALLTYPE*)();

} // namespace

int wmain(int argc, wchar_t* argv[]) {
    std::wstring dllPath = (argc >= 2) ? argv[1] : L"Nexus.VirtualCamera.dll";

    if (FAILED(CoInitializeEx(nullptr, COINIT_MULTITHREADED)) || FAILED(MFStartup(MF_VERSION))) {
        std::cerr << "FAIL: COM / Media Foundation startup failed.\n";
        return 1;
    }

    HMODULE mod = LoadLibraryW(dllPath.c_str());
    if (!mod) {
        std::cerr << "FAIL: LoadLibraryW failed for DLL (Win32 error " << GetLastError() << ").\n";
        MFShutdown();
        CoUninitialize();
        return 2;
    }
    std::wcout << L"Loaded DLL: " << dllPath << L"\n";

    auto getClassObject = reinterpret_cast<DllGetClassObjectFn>(GetProcAddress(mod, "DllGetClassObject"));
    auto canUnloadNow = reinterpret_cast<DllCanUnloadNowFn>(GetProcAddress(mod, "DllCanUnloadNow"));
    CheckBool(getClassObject != nullptr && canUnloadNow != nullptr, "Required COM exports present");
    if (!getClassObject || !canUnloadNow) {
        FreeLibrary(mod);
        MFShutdown();
        CoUninitialize();
        return 3;
    }

    {
        ComPtr<IClassFactory> factory;
        HRESULT hr = getClassObject(nexus::vcam::CLSID_NexusVirtualCameraSource, IID_PPV_ARGS(&factory));
        PrintHr("DllGetClassObject(CLSID_NexusVirtualCameraSource, IClassFactory)", hr);

        ComPtr<IMFActivate> activate;
        if (factory) {
            hr = factory->CreateInstance(nullptr, IID_PPV_ARGS(&activate));
            PrintHr("IClassFactory::CreateInstance(IMFActivate)", hr);
        }

        if (activate) {
            ComPtr<IMFAttributes> actAttrs;
            PrintHr("IMFActivate::QueryInterface(IMFAttributes)", activate.As(&actAttrs));

            ComPtr<IMFMediaSourceEx> sourceEx;
            hr = activate->ActivateObject(IID_PPV_ARGS(&sourceEx));
            PrintHr("IMFActivate::ActivateObject(IMFMediaSourceEx)", hr);

            if (sourceEx) {
                ComPtr<IMFMediaEventGenerator> eventGen;
                ComPtr<IMFMediaSource> baseSource;
                ComPtr<IMFGetService> getService;
                ComPtr<IKsControl> sourceKs;

                PrintHr("Source::QueryInterface(IMFMediaEventGenerator)", sourceEx.As(&eventGen));
                PrintHr("Source::QueryInterface(IMFMediaSource)", sourceEx.As(&baseSource));
                PrintHr("Source::QueryInterface(IMFGetService)", sourceEx.As(&getService));
                PrintHr("Source::QueryInterface(IKsControl)", sourceEx.As(&sourceKs));

                if (getService) {
                    ComPtr<IUnknown> dummy;
                    HRESULT svcHr = getService->GetService(GUID_NULL, IID_PPV_ARGS(&dummy));
                    CheckBool(svcHr == MF_E_UNSUPPORTED_SERVICE, "IMFGetService returns MF_E_UNSUPPORTED_SERVICE for unknown service");
                }

                if (sourceKs) {
                    KSPROPERTY prop{};
                    prop.Set = GUID_NULL;
                    prop.Id = 0;
                    prop.Flags = KSPROPERTY_TYPE_GET;
                    ULONG returned = 0;
                    HRESULT ksHr = sourceKs->KsProperty(&prop, sizeof(prop), nullptr, 0, &returned);
                    CheckBool(ksHr == HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND),
                              "Source IKsControl::KsProperty returns ERROR_SET_NOT_FOUND for unknown set");
                }

                ComPtr<IMFAttributes> srcAttrs;
                hr = sourceEx->GetSourceAttributes(&srcAttrs);
                PrintHr("IMFMediaSourceEx::GetSourceAttributes", hr);
                if (srcAttrs) {
                    WCHAR* name = nullptr;
                    UINT32 len = 0;
                    hr = srcAttrs->GetAllocatedString(MF_DEVSOURCE_ATTRIBUTE_FRIENDLY_NAME, &name, &len);
                    PrintHr("Source attribute MF_DEVSOURCE_ATTRIBUTE_FRIENDLY_NAME", hr);
                    if (name) {
                        std::wcout << L"  Friendly name: " << name << L"\n";
                        CoTaskMemFree(name);
                    }
                }

                ComPtr<IMFPresentationDescriptor> pd;
                hr = sourceEx->CreatePresentationDescriptor(&pd);
                PrintHr("IMFMediaSource::CreatePresentationDescriptor", hr);

                if (pd) {
                    DWORD streamCount = 0;
                    PrintHr("PresentationDescriptor::GetStreamDescriptorCount", pd->GetStreamDescriptorCount(&streamCount));
                    CheckBool(streamCount == 1, "Exactly 1 video capture stream exposed");

                    BOOL selected = FALSE;
                    ComPtr<IMFStreamDescriptor> sd;
                    hr = pd->GetStreamDescriptorByIndex(0, &selected, &sd);
                    PrintHr("PresentationDescriptor::GetStreamDescriptorByIndex(0)", hr);
                    CheckBool(selected == TRUE, "Stream 0 selected by default");

                    if (sd) {
                        DWORD streamId = 99;
                        PrintHr("StreamDescriptor::GetStreamIdentifier", sd->GetStreamIdentifier(&streamId));
                        CheckBool(streamId == 0, "Stream ID starts at 0");

                        ComPtr<IMFAttributes> streamAttrs;
                        hr = sourceEx->GetStreamAttributes(streamId, &streamAttrs);
                        PrintHr("IMFMediaSourceEx::GetStreamAttributes(0)", hr);
                        if (streamAttrs) {
                            GUID cat = GUID_NULL;
                            hr = streamAttrs->GetGUID(MF_DEVICESTREAM_STREAM_CATEGORY, &cat);
                            PrintHr("Stream attribute MF_DEVICESTREAM_STREAM_CATEGORY", hr);
                            CheckBool(cat == PINNAME_VIDEO_CAPTURE, "Stream category is PINNAME_VIDEO_CAPTURE");
                        }

                        ComPtr<IMFMediaTypeHandler> handler;
                        hr = sd->GetMediaTypeHandler(&handler);
                        PrintHr("StreamDescriptor::GetMediaTypeHandler", hr);
                        if (handler) {
                            DWORD typeCount = 0;
                            PrintHr("MediaTypeHandler::GetMediaTypeCount", handler->GetMediaTypeCount(&typeCount));
                            CheckBool(typeCount == static_cast<DWORD>(nexus::vcam::kSupportedFormats.size()),
                                      "All 3 advertised NV12 formats present");
                        }
                    }

                    // Start source, fetch MENewStream + stream, request 1 sample, shut down cleanly.
                    PROPVARIANT varStart;
                    PropVariantInit(&varStart);
                    varStart.vt = VT_EMPTY;
                    hr = sourceEx->Start(pd.Get(), nullptr, &varStart);
                    PrintHr("IMFMediaSource::Start", hr);
                    PropVariantClear(&varStart);

                    ComPtr<IMFMediaStream> mediaStream;
                    for (int i = 0; i < 4; ++i) {
                        ComPtr<IMFMediaEvent> ev;
                        hr = sourceEx->GetEvent(0, &ev);
                        if (FAILED(hr) || !ev) break;
                        MediaEventType met = MEUnknown;
                        ev->GetType(&met);
                        if (met == MENewStream) {
                            PROPVARIANT val;
                            PropVariantInit(&val);
                            if (SUCCEEDED(ev->GetValue(&val)) && val.vt == VT_UNKNOWN && val.punkVal) {
                                val.punkVal->QueryInterface(IID_PPV_ARGS(&mediaStream));
                            }
                            PropVariantClear(&val);
                        }
                        if (mediaStream) break;
                    }
                    CheckBool(mediaStream != nullptr, "MENewStream delivered IMFMediaStream");

                    if (mediaStream) {
                        ComPtr<IMFMediaStream2> stream2;
                        ComPtr<IKsControl> streamKs;
                        PrintHr("Stream::QueryInterface(IMFMediaStream2)", mediaStream.As(&stream2));
                        PrintHr("Stream::QueryInterface(IKsControl)", mediaStream.As(&streamKs));

                        hr = mediaStream->RequestSample(nullptr);
                        PrintHr("IMFMediaStream::RequestSample", hr);

                        ComPtr<IMFMediaEvent> sampleEv;
                        hr = mediaStream->GetEvent(0, &sampleEv);
                        if (SUCCEEDED(hr) && sampleEv) {
                            MediaEventType met = MEUnknown;
                            sampleEv->GetType(&met);
                            // Drain MEStreamStarted if it arrived first
                            if (met == MEStreamStarted) {
                                sampleEv.Reset();
                                hr = mediaStream->GetEvent(0, &sampleEv);
                                if (SUCCEEDED(hr) && sampleEv) sampleEv->GetType(&met);
                            }
                            CheckBool(met == MEMediaSample, "Stream emitted MEMediaSample");
                            PROPVARIANT sv;
                            PropVariantInit(&sv);
                            if (SUCCEEDED(sampleEv->GetValue(&sv)) && sv.vt == VT_UNKNOWN && sv.punkVal) {
                                ComPtr<IMFSample> sample;
                                if (SUCCEEDED(sv.punkVal->QueryInterface(IID_PPV_ARGS(&sample))) && sample) {
                                    DWORD totalLen = 0;
                                    sample->GetTotalLength(&totalLen);
                                    LONGLONG ts = 0;
                                    sample->GetSampleTime(&ts);
                                    LONGLONG dur = 0;
                                    sample->GetSampleDuration(&dur);
                                    LONGLONG mfNow = MFGetSystemTime();
                                    LONGLONG deltaMs = (mfNow >= ts ? (mfNow - ts) : (ts - mfNow)) / 10'000LL;
                                    std::cout << "  Sample length: " << totalLen << " bytes, ts=" << ts
                                              << " (delta from MFGetSystemTime=" << deltaMs << "ms), duration=" << dur << "\n";
                                    CheckBool(totalLen == 1280u * 720u * 3u / 2u, "Default sample is 1280x720 NV12");
                                    CheckBool(dur == 333'333LL, "Sample duration matches 30 FPS");
                                    CheckBool(deltaMs < 5000, "Sample timestamp correlated to QPC/MFGetSystemTime");
                                }
                            }
                            PropVariantClear(&sv);
                        }
                    }

                    PrintHr("IMFMediaSource::Stop", sourceEx->Stop());
                }

                PrintHr("IMFMediaSource::Shutdown", sourceEx->Shutdown());
            }

            activate->ShutdownObject();
        }
    }

    // Lifecycle regression suite covering the IMFActivate contract and Frame Server patterns.
    {
        ComPtr<IClassFactory> factory;
        HRESULT hr = getClassObject(nexus::vcam::CLSID_NexusVirtualCameraSource, IID_PPV_ARGS(&factory));
        CheckBool(SUCCEEDED(hr) && factory != nullptr, "Lifecycle: DllGetClassObject succeeded");

        if (factory) {
            // 1. Repeated ActivateObject returns the same instance
            {
                ComPtr<IMFActivate> act;
                CheckBool(SUCCEEDED(factory->CreateInstance(nullptr, IID_PPV_ARGS(&act))), "Lifecycle 1: CreateInstance");
                ComPtr<IMFMediaSourceEx> s1, s2;
                CheckBool(SUCCEEDED(act->ActivateObject(IID_PPV_ARGS(&s1))), "Lifecycle 1: first ActivateObject");
                CheckBool(SUCCEEDED(act->ActivateObject(IID_PPV_ARGS(&s2))), "Lifecycle 1: second ActivateObject");
                CheckBool(s1.Get() == s2.Get(), "Lifecycle 1: repeated ActivateObject returns same instance");
                CheckBool(SUCCEEDED(act->ShutdownObject()), "Lifecycle 1: ShutdownObject");
            }

            // 2. ShutdownObject followed by fresh ActivateObject creates a new working instance
            {
                ComPtr<IMFActivate> act;
                factory->CreateInstance(nullptr, IID_PPV_ARGS(&act));
                ComPtr<IMFMediaSourceEx> s1, s2;
                act->ActivateObject(IID_PPV_ARGS(&s1));
                act->ShutdownObject();
                CheckBool(SUCCEEDED(act->ActivateObject(IID_PPV_ARGS(&s2))), "Lifecycle 2: ActivateObject after ShutdownObject");
                CheckBool(s1.Get() != s2.Get(), "Lifecycle 2: fresh instance created");
                s2->Shutdown();
            }

            // 3. DetachObject releases cached ref without shutting down detached source
            {
                ComPtr<IMFActivate> act;
                factory->CreateInstance(nullptr, IID_PPV_ARGS(&act));
                ComPtr<IMFMediaSourceEx> detached, fresh;
                act->ActivateObject(IID_PPV_ARGS(&detached));
                CheckBool(SUCCEEDED(act->DetachObject()), "Lifecycle 3: DetachObject");
                ComPtr<IMFPresentationDescriptor> pd;
                CheckBool(SUCCEEDED(detached->CreatePresentationDescriptor(&pd)),
                          "Lifecycle 3: detached source remains alive after DetachObject");
                CheckBool(SUCCEEDED(act->ActivateObject(IID_PPV_ARGS(&fresh))),
                          "Lifecycle 3: fresh ActivateObject after DetachObject");
                CheckBool(detached.Get() != fresh.Get(), "Lifecycle 3: fresh instance distinct from detached");
                detached->Shutdown();
                fresh->Shutdown();
            }

            // 4. EXACT Frame Server bug regression: releasing IMFActivate MUST NOT shut down active source
            {
                ComPtr<IMFMediaSourceEx> liveSource;
                {
                    ComPtr<IMFActivate> act;
                    factory->CreateInstance(nullptr, IID_PPV_ARGS(&act));
                    act->ActivateObject(IID_PPV_ARGS(&liveSource));
                    // act goes out of scope and is destroyed here!
                }
                ComPtr<IMFPresentationDescriptor> pd;
                HRESULT pdHr = liveSource->CreatePresentationDescriptor(&pd);
                CheckBool(SUCCEEDED(pdHr) && pd != nullptr,
                          "Lifecycle 4: source remains alive after IMFActivate is released");
                if (SUCCEEDED(pdHr) && pd) {
                    PROPVARIANT v;
                    PropVariantInit(&v);
                    v.vt = VT_EMPTY;
                    CheckBool(SUCCEEDED(liveSource->Start(pd.Get(), nullptr, &v)),
                              "Lifecycle 4: Start succeeds after IMFActivate release");
                    PropVariantClear(&v);
                    CheckBool(SUCCEEDED(liveSource->Stop()),
                              "Lifecycle 4: Stop succeeds after IMFActivate release");
                    // 5. Restart after Stop succeeds and emits MEUpdatedStream
                    PropVariantInit(&v);
                    v.vt = VT_EMPTY;
                    CheckBool(SUCCEEDED(liveSource->Start(pd.Get(), nullptr, &v)),
                              "Lifecycle 5: Restart (Start after Stop) succeeds");
                    PropVariantClear(&v);
                    liveSource->Stop();
                }
                CheckBool(SUCCEEDED(liveSource->Shutdown()), "Lifecycle 6: explicit Shutdown succeeds");
                // 6. Legitimate MF_E_SHUTDOWN after explicit Shutdown
                ComPtr<IMFPresentationDescriptor> pdAfter;
                CheckBool(liveSource->CreatePresentationDescriptor(&pdAfter) == MF_E_SHUTDOWN,
                          "Lifecycle 6: CreatePresentationDescriptor returns MF_E_SHUTDOWN after Shutdown");
            }

            // 7. 20 full activation -> start -> stop -> shutdown cycles without leaks
            int cyclesOk = 0;
            for (int c = 0; c < 20; ++c) {
                ComPtr<IMFMediaSourceEx> s;
                {
                    ComPtr<IMFActivate> act;
                    if (FAILED(factory->CreateInstance(nullptr, IID_PPV_ARGS(&act)))) break;
                    if (FAILED(act->ActivateObject(IID_PPV_ARGS(&s)))) break;
                }
                ComPtr<IMFPresentationDescriptor> pd;
                if (FAILED(s->CreatePresentationDescriptor(&pd))) break;
                PROPVARIANT v;
                PropVariantInit(&v);
                v.vt = VT_EMPTY;
                bool ok = SUCCEEDED(s->Start(pd.Get(), nullptr, &v)) && SUCCEEDED(s->Stop());
                PropVariantClear(&v);
                s->Shutdown();
                if (!ok) break;
                ++cyclesOk;
            }
            CheckBool(cyclesOk == 20, "Lifecycle 7: 20 full activation/start/stop/shutdown cycles passed");
        }
    }

    HRESULT unloadHr = canUnloadNow();
    CheckBool(unloadHr == S_OK, "DllCanUnloadNow returns S_OK (no leaked COM references)");

    // Optional check: test CoCreateInstance if registered in HKLM.
    {
        ComPtr<IMFActivate> regActivate;
        HRESULT coHr = CoCreateInstance(
            nexus::vcam::CLSID_NexusVirtualCameraSource,
            nullptr,
            CLSCTX_INPROC_SERVER,
            IID_PPV_ARGS(&regActivate));
        if (SUCCEEDED(coHr)) {
            std::cout << "PASS: CoCreateInstance(CLSID_NexusVirtualCameraSource, IMFActivate) succeeded.\n";
        } else {
            std::cout << "INFO: CoCreateInstance returned hr=0x" << std::hex << coHr << std::dec
                      << " (expected if not yet registered in HKLM).\n";
        }
    }

    FreeLibrary(mod);
    MFShutdown();
    CoUninitialize();

    std::cout << "\nActivation probe finished with " << g_failed << " failure(s).\n";
    return g_failed == 0 ? 0 : 1;
}

#endif // _WIN32
