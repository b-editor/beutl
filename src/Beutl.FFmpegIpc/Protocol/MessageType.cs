namespace Beutl.FFmpegIpc.Protocol;

public enum MessageType
{
    // ライフサイクル
    // default(MessageType) / 未設定・破損メッセージを表すセンチネル。意味のあるメッセージには使わない
    Unknown = 0,
    HandshakeAck = 1,
    Shutdown = 3,

    // デコード
    OpenFile = 10,
    OpenFileResult = 11,
    ReadVideo = 12,
    ReadVideoResult = 13,
    ReadAudio = 14,
    ReadAudioResult = 15,
    CloseReader = 16,
    CloseReaderResult = 17,

    // エンコード
    StartEncode = 30,
    StartEncodeAck = 31,
    RequestFrame = 32,
    ProvideFrame = 33,
    RequestSample = 34,
    ProvideSample = 35,
    EncodeComplete = 37,
    CancelEncode = 38,

    // コーデック/フォーマット照会
    QueryCodecs = 40,
    QueryCodecsResult = 41,
    QueryPixelFormats = 42,
    QueryPixelFormatsResult = 43,
    QuerySampleRates = 44,
    QuerySampleRatesResult = 45,
    QueryAudioFormats = 46,
    QueryAudioFormatsResult = 47,
    QueryEncoderOptions = 48,
    QueryEncoderOptionsResult = 49,

    StartPreviewEncoder = 50,
    StartPreviewEncoderResult = 51,
    EncodePreviewFrame = 52,
    EncodePreviewFrameResult = 53,
    StartPreviewDecoder = 54,
    StartPreviewDecoderResult = 55,
    DecodePreviewPacket = 56,
    DecodePreviewPacketResult = 57,

    // HTML ページの描画 (Beutl.CefWorker)
    OpenHtmlPage = 60,
    OpenHtmlPageResult = 61,
    RenderHtmlFrame = 62,
    RenderHtmlFrameResult = 63,
    CloseHtmlPage = 64,
    CloseHtmlPageResult = 65,
    QueryHtmlWorker = 66,
    QueryHtmlWorkerResult = 67,
    MeasureHtmlClips = 68,
    MeasureHtmlClipsResult = 69,
    QueryHtmlPage = 70,
    QueryHtmlPageResult = 71,

    // エラー
    Error = 99,
}
