#include "native.hpp"
#include <cstring>
#include <mutex>

// A line of bytes between two computers that do not reach each other at an address, such as for the media of a project. One end makes
// an offer and gets an answer to it. Each of the two has the candidates of its end in it, so that nothing else has to be told.

// Kinds: 1 all candidates of this end are known, 2 the line is open, 3 there is room for more again, 4 the line has ended.
using ChannelCallback = void (*)(int64_t token, int kind);
// May wait, and then the other end waits as well once the buffers are full.
using BytesCallback = void (*)(int64_t token, const uint8_t *data, int size);

// What one computer sends before it hears of the other one again. The usual megabyte lets only 10 MB a second through when an answer
// takes a tenth of a second.
static constexpr size_t Window = 4 * 1024 * 1024;
// There is room for more once no more than this waits to be sent.
static constexpr size_t Room = 512 * 1024;

struct Channel {
    std::shared_ptr<rtc::PeerConnection> pc;
    std::shared_ptr<rtc::DataChannel> dc;
    ~Channel() {
        if (dc) dc->resetCallbacks();
        if (pc) { pc->resetCallbacks(); pc->close(); }
    }
};

// offer is null for the end that makes one.
API Channel *beutl_channel_create(const char *offer, const IceServer *servers, int count, int64_t token, ChannelCallback callback, BytesCallback bytes) {
    try {
        static std::once_flag isSet;
        std::call_once(isSet, [] {
            rtc::SctpSettings settings;
            settings.sendBufferSize = settings.recvBufferSize = Window;
            rtc::SetSctpSettings(settings);
        });
        auto channel = std::make_unique<Channel>();
        channel->pc = std::make_shared<rtc::PeerConnection>(configure(servers, count));
        channel->pc->onGatheringStateChange([=](rtc::PeerConnection::GatheringState state) {
            if (state == rtc::PeerConnection::GatheringState::Complete) callback(token, 1);
        });
        channel->pc->onStateChange([=](rtc::PeerConnection::State state) {
            if (state == rtc::PeerConnection::State::Disconnected || state == rtc::PeerConnection::State::Failed || state == rtc::PeerConnection::State::Closed)
                callback(token, 4);
        });
        rtc::DataChannelInit init;
        init.negotiated = true;
        init.id = 0;
        channel->dc = channel->pc->createDataChannel("beutl-contents", init);
        channel->dc->setBufferedAmountLowThreshold(Room);
        channel->dc->onOpen([=]() { callback(token, 2); });
        channel->dc->onBufferedAmountLow([=]() { callback(token, 3); });
        channel->dc->onClosed([=]() { callback(token, 4); });
        channel->dc->onMessage([=](rtc::binary data) { bytes(token, reinterpret_cast<const uint8_t *>(data.data()), int(data.size())); }, [](std::string) {});
        if (offer) channel->pc->setRemoteDescription(rtc::Description(offer, "offer"));
        channel->pc->setLocalDescription(offer ? rtc::Description::Type::Answer : rtc::Description::Type::Offer);
        return channel.release();
    } catch (const std::exception &e) { lastError = e.what(); return nullptr; }
}

// The offer or the answer of this end, with the candidates that are known by now. Returns its length, and copies it only when it fits.
API int beutl_channel_description(Channel *channel, char *buffer, int size) {
    try {
        const auto description = channel->pc->localDescription();
        const std::string text = description ? std::string(*description) : "";
        if (int(text.size()) <= size) std::memcpy(buffer, text.data(), text.size());
        return int(text.size());
    } catch (const std::exception &e) { lastError = e.what(); return -1; }
}

API int beutl_channel_answer(Channel *channel, const char *answer) {
    try { channel->pc->setRemoteDescription(rtc::Description(answer, "answer")); return 0; }
    catch (const std::exception &e) { lastError = e.what(); return -1; }
}

// Returns how many bytes wait to be sent now, or -1 once the line has ended. A message has at most 256 KB.
API int64_t beutl_channel_send(Channel *channel, const uint8_t *data, int size) {
    try {
        channel->dc->send(reinterpret_cast<const std::byte *>(data), size_t(size));
        return int64_t(channel->dc->bufferedAmount());
    } catch (const std::exception &e) { lastError = e.what(); return -1; }
}

// Waits until no callback runs any more.
API void beutl_channel_delete(Channel *channel) { delete channel; }
