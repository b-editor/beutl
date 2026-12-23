#import "BeutlAVFShim.h"

AVAssetWriterInput *_Nullable BeutlAVFCreateWriterInput(
    AVAssetWriter *writer,
    AVMediaType mediaType,
    NSDictionary<NSString *, id> *outputSettings,
    NSString *_Nullable __autoreleasing *_Nonnull failureReason)
{
    *failureReason = nil;
    @try {
        if (![writer canApplyOutputSettings:outputSettings forMediaType:mediaType]) {
            return nil;
        }

        return [[AVAssetWriterInput alloc] initWithMediaType:mediaType outputSettings:outputSettings];
    } @catch (NSException *exception) {
        *failureReason = exception.reason ?: exception.name;
        return nil;
    }
}
