#pragma once

#import <AVFoundation/AVFoundation.h>
#import <VideoToolbox/VideoToolbox.h>

NS_ASSUME_NONNULL_BEGIN

// AVAssetWriter raises an NSException for settings it cannot take, which Swift cannot catch.
// Nil when the writer does not take the settings; failureReason is set when it raised.
FOUNDATION_EXPORT AVAssetWriterInput *_Nullable BeutlAVFCreateWriterInput(
    AVAssetWriter *writer,
    AVMediaType mediaType,
    NSDictionary<NSString *, id> *outputSettings,
    NSString *_Nullable __autoreleasing *_Nonnull failureReason);

// Swift sees only the asynchronous form of this, for which a caller that waits would need another thread.
// Nil when it worked, and otherwise what went wrong, also where it raised an NSException.
FOUNDATION_EXPORT NSString *_Nullable BeutlVTProcess(
    VTFrameProcessor *processor, id<VTFrameProcessorParameters> parameters) API_AVAILABLE(macos(15.4));

NS_ASSUME_NONNULL_END
