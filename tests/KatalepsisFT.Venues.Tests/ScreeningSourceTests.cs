using System.Text.Json;
using FluentAssertions;
using KatalepsisFT.Application.Screening;
using KatalepsisFT.Domain.Screening;
using KatalepsisFT.Venues.Screening;

namespace KatalepsisFT.Venues.Tests;

/// <summary>
/// The outside sources of sanctions-list screening, on answers recorded from the real sources on 8 December 2026.
/// Rows of OFAC's files are as published, except that long remarks are cut where marked with "…".
/// </summary>
public class ScreeningSourceTests
{
    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    // Four rows of sdn.csv. The last is cut by OFAC itself at 1,000 characters of remarks, in the middle of an address.
    private const string Sdn = """
        36,"AEROCARIBBEAN AIRLINES",-0- ,"CUBA",-0- ,-0- ,-0- ,-0- ,-0- ,-0- ,-0- ,-0- 
        27307,"LAZARUS GROUP",-0- ,"DPRK3",-0- ,-0- ,-0- ,-0- ,-0- ,-0- ,-0- ,"Digital Currency Address - ETH 0x098B716B8Aaf21512996dC57EB0615e2383E2f96; alt. Digital Currency Address - ETH 0xa0e1c89Ef1a489c9C7dE96311eD5Ce5D32c20E4B; Secondary sanctions risk: North Korea Sanctions Regulations, sections 510.201 and 510.210; a.k.a. 'HIDDEN COBRA'; a.k.a. 'WHOIS HACKIN"
        32313,"HEBEI ATUN TRADING CO., LTD.",-0- ,"ILLICIT-DRUGS-EO14059",-0- ,-0- ,-0- ,-0- ,-0- ,-0- ,-0- ,"Website www.atunchemical.com; Digital Currency Address - XBT 1JPfVv5cWRLx1js9NWxg46dG2CGbeRz4th; Unified Social Credit Code (USCC) 91130104MA09YL9T2W (China); a.k.a. 'HBATUN'."
        18647,"ISIL KHORASAN",-0- ,"FTO] [SDGT",-0- ,-0- ,-0- ,-0- ,-0- ,-0- ,-0- ,"Digital Currency Address - TRX TLvHGDp9EsHM3UfygE1TRzUo92a5tuVy6; alt. Digital Currency Address - TRX TSbGiFzG9xFXUYgGA6Rw"
        """;

    // The matching rows of sdn_comments.csv: each carries straight on from where the remarks above stop.
    private const string Comments = """
        27307,"G TEAM'; a.k.a. 'RED DOT'; a.k.a. 'TEMP.HERMIT'; a.k.a. 'GROUP 77'; a.k.a. 'ZINC'; a.k.a. 'APT-C-26'; a.k.a. 'APPLEWORM'."
        18647,"bS3jvKNpeA4c3R; alt. Digital Currency Address - TRX TVXHp8bMrpRd5HGy3w1yu9f87qwRrMHFp8; alt. Digital Currency Address - USDT TQ8a74SiDig3EDSC14tosLACWLbvaNYwCJ."
        """;

    private static string Lines(string text) => string.Join("\n", text.Split('\n').Select(l => l.TrimStart())) + "\n\u001a";

    [Fact]
    public void Ofac_ReadsEveryAddressOfAnEntry_WithItsNameNumberAndProgramme()
    {
        IReadOnlyList<ListedAddress> listed = OfacSdnList.Parse(Lines(Sdn), Lines(Comments), fewestEntries: 1);

        listed.Should().Contain(new ListedAddress("ETH", "0x098B716B8Aaf21512996dC57EB0615e2383E2f96", "LAZARUS GROUP", 27307, "DPRK3"));
        listed.Should().Contain(new ListedAddress("ETH", "0xa0e1c89Ef1a489c9C7dE96311eD5Ce5D32c20E4B", "LAZARUS GROUP", 27307, "DPRK3"));
        listed.Should().Contain(new ListedAddress("XBT", "1JPfVv5cWRLx1js9NWxg46dG2CGbeRz4th", "HEBEI ATUN TRADING CO., LTD.", 32313, "ILLICIT-DRUGS-EO14059"));
        listed.Should().NotContain(a => a.EntityId == 36);
    }

    [Fact]
    public void Ofac_JoinsAnAddressCutBetweenTheTwoFiles_AndReadsTheOnesInTheSecondFile()
    {
        IReadOnlyList<ListedAddress> listed = OfacSdnList.Parse(Lines(Sdn), Lines(Comments), fewestEntries: 1);

        listed.Where(a => a.EntityId == 18647).Select(a => (a.Currency, a.Address)).Should().Equal(
            ("TRX", "TLvHGDp9EsHM3UfygE1TRzUo92a5tuVy6"),
            // Cut after "…GA6Rw" in the first file; the rest is the start of the second.
            ("TRX", "TSbGiFzG9xFXUYgGA6RwbS3jvKNpeA4c3R"),
            ("TRX", "TVXHp8bMrpRd5HGy3w1yu9f87qwRrMHFp8"),
            // The full stop that ends the remarks is not part of the address.
            ("USDT", "TQ8a74SiDig3EDSC14tosLACWLbvaNYwCJ")
        );
        listed.First(a => a.EntityId == 18647).Program.Should().Be("FTO, SDGT");
    }

    [Fact]
    public void Ofac_RefusesAFileThatIsNotTheList()
    {
        Action tooShort = () => OfacSdnList.Parse(Lines(Sdn), Lines(Comments));
        Action notCsv = () => OfacSdnList.Parse("<html><body>Service unavailable</body></html>", string.Empty);

        tooShort.Should().Throw<ScreeningException>().Which.Refused.Should().BeFalse();
        notCsv.Should().Throw<ScreeningException>();
    }

    [Theory]
    [InlineData("")]
    [InlineData("<html><body>Service unavailable</body></html>")]
    public void Ofac_RefusesTheListWhenTheFileOfContinuedRemarksIsNotThatFile(string remarks)
    {
        // Read alone, the first file gives 3 of this list's 7 addresses and nothing says the rest are missing.
        Action read = () => OfacSdnList.Parse(Lines(Sdn), remarks, fewestEntries: 1);

        read.Should().Throw<ScreeningException>().Which.Refused.Should().BeFalse();
    }

    [Fact]
    public void OnChainList_AsksAboutEachAddress_AndReadsYesAndNo()
    {
        string[] addresses = ["0x098b716b8aaf21512996dc57eb0615e2383e2f96", "0xd8da6bf26964af9d7eed9e03e53415d37aa96045"];

        string asked = JsonSerializer.Serialize(ChainReader.ListCalls(addresses));
        IReadOnlySet<string> listed = ChainReader.ParseListed(
            Json("""[{"jsonrpc":"2.0","id":0,"result":"0x0000000000000000000000000000000000000000000000000000000000000001"},{"jsonrpc":"2.0","id":1,"result":"0x0000000000000000000000000000000000000000000000000000000000000000"}]"""),
            addresses
        );

        asked.Should().Contain("\"to\":\"0x40C57923924B5c5c5455c48D93317139ADDaC8fb\"");
        asked.Should().Contain("\"data\":\"0xdf592f7d000000000000000000000000098b716b8aaf21512996dc57eb0615e2383e2f96\"");
        listed.Should().BeEquivalentTo(["0x098b716b8aaf21512996dc57eb0615e2383e2f96"]);
    }

    [Theory]
    // One address left without an answer.
    [InlineData("""[{"jsonrpc":"2.0","id":0,"result":"0x0000000000000000000000000000000000000000000000000000000000000000"}]""")]
    // The contract is not on this chain: the node answers with nothing (Base, 8 December 2026).
    [InlineData("""[{"jsonrpc":"2.0","id":0,"result":"0x"},{"jsonrpc":"2.0","id":1,"result":"0x"}]""")]
    [InlineData("""{"jsonrpc":"2.0","id":null,"error":{"code":-32600,"message":"batch too large"}}""")]
    // Words of the right length that are neither a yes nor a no.
    [InlineData("""[{"jsonrpc":"2.0","id":0,"result":"0x0000000000000000000000000000000000000000000000000000000000000001"},{"jsonrpc":"2.0","id":1,"result":"0x0000000000000000000000000000000000000000000000000000000000000002"}]""")]
    [InlineData("""[{"jsonrpc":"2.0","id":0,"result":"0x0000000000000000000000000000000000000000000000000000000000000000"},{"jsonrpc":"2.0","id":1,"result":"0x08c379a000000000000000000000000000000000000000000000000000000000"}]""")]
    public void OnChainList_AnAnswerShortOfYesOrNoForEveryAddress_IsAnError_NotNotListed(string answer)
    {
        Action read = () => ChainReader.ParseListed(Json(answer), ["0x098b716b8aaf21512996dc57eb0615e2383e2f96", "0xd8da6bf26964af9d7eed9e03e53415d37aa96045"]);

        read.Should().Throw<ScreeningException>();
    }

    [Fact]
    public void EvmTransfer_NamesTheSenderTheContractAndBothSidesOfTheTokenTransfer_EachOnce()
    {
        // A USDT transfer on Ethereum, 0xcf51748c…4eca32; only the fields that are read are kept.
        JsonElement answers = Json(
            """
            [{"jsonrpc":"2.0","id":0,"result":{"hash":"0xcf51748c142beec1ef2c8f75f0e71898e4856703b6c76775d7910285694eca32","from":"0xd47a1bdc6872ad2fd16e50149baa9924c653e624","to":"0xdac17f958d2ee523a2206206994597c13d831ec7","value":"0x0","input":"0xa9059cbb000000000000000000000000bffb92f5f0d05fb3ac3dc24221c8468e689f91d1000000000000000000000000000000000000000000000000000000000a7f0a1f"}},
             {"jsonrpc":"2.0","id":1,"result":{"status":"0x1","contractAddress":null,"logs":[{"address":"0xdac17f958d2ee523a2206206994597c13d831ec7","topics":["0xddf252ad1be2c89b69c2b068fc378daa952ba7f163c4a11628f55a4df523b3ef","0x000000000000000000000000d47a1bdc6872ad2fd16e50149baa9924c653e624","0x000000000000000000000000bffb92f5f0d05fb3ac3dc24221c8468e689f91d1"],"data":"0x000000000000000000000000000000000000000000000000000000000a7f0a1f"}]}}]
            """
        );

        (IReadOnlyList<TransferParty> parties, bool complete, _) = ChainReader.ParseEvmTransfer(answers)!.Value;

        complete.Should().BeTrue();
        parties.Should().Equal(
            new TransferParty("0xd47a1bdc6872ad2fd16e50149baa9924c653e624", "Sender, Token sender"),
            new TransferParty("0xdac17f958d2ee523a2206206994597c13d831ec7", "Recipient"),
            new TransferParty("0xbffb92f5f0d05fb3ac3dc24221c8468e689f91d1", "Token recipient")
        );
    }

    [Fact]
    public void EvmTransfer_AHashTheChainDoesNotKnow_IsNotFound_AndOneNotYetConfirmedIsRefused()
    {
        JsonElement unknown = Json("""[{"jsonrpc":"2.0","id":0,"result":null},{"jsonrpc":"2.0","id":1,"result":null}]""");
        JsonElement pending = Json("""[{"jsonrpc":"2.0","id":0,"result":{"from":"0xd47a1bdc6872ad2fd16e50149baa9924c653e624","to":"0xdac17f958d2ee523a2206206994597c13d831ec7"}},{"jsonrpc":"2.0","id":1,"result":null}]""");
        Action readPending = () => ChainReader.ParseEvmTransfer(pending);

        ChainReader.ParseEvmTransfer(unknown).Should().BeNull();
        readPending.Should().Throw<ScreeningException>().Which.Refused.Should().BeTrue();
    }

    [Fact]
    public void EvmTransfer_ANodeThatRefusesIsAnError_ButOneThatDoesNotKnowTheHashIsNotAskedForMore()
    {
        // Both recorded on 8 December 2026 for a hash no chain knows: BNB Chain's public node refuses both questions,
        // Arbitrum's says it does not know the transaction and refuses the second.
        JsonElement refused = Json(
            """[{"jsonrpc":"2.0","error":{"code":-32602,"message":"Archive requests require a personal token. Get one at: https://www.allnodes.com/publicnode"},"id":0},{"jsonrpc":"2.0","error":{"code":-32602,"message":"Archive requests require a personal token. Get one at: https://www.allnodes.com/publicnode"},"id":1}]"""
        );
        JsonElement unknown = Json(
            """[{"id":0,"jsonrpc":"2.0","result":null},{"jsonrpc":"2.0","error":{"code":-32602,"message":"Archive requests require a personal token. Get one at: https://www.allnodes.com/publicnode"},"id":1}]"""
        );
        Action read = () => ChainReader.ParseEvmTransfer(refused);

        read.Should().Throw<ScreeningException>().Which.Refused.Should().BeFalse();
        ChainReader.ParseEvmTransfer(unknown).Should().BeNull();
    }

    [Theory]
    // A plain send of the chain's own coin, and a token's transferFrom: everything they move is named.
    [InlineData("0x", true)]
    [InlineData("0x23b872dd000000000000000000000000d47a1bdc6872ad2fd16e50149baa9924c653e624000000000000000000000000bffb92f5f0d05fb3ac3dc24221c8468e689f91d1000000000000000000000000000000000000000000000000000000000a7f0a1f", true)]
    // Any other call, here a "multisend": the contract can pass coins on to addresses that appear in no event.
    [InlineData("0xe63d38ed0000000000000000000000000000000000000000000000000000000000000040", false)]
    public void EvmTransfer_IsCompleteOnlyWhenNothingCanHaveMovedUnseen(string input, bool complete)
    {
        JsonElement answers = Json(
            """[{"id":0,"result":{"from":"0xd47a1bdc6872ad2fd16e50149baa9924c653e624","to":"0xbffb92f5f0d05fb3ac3dc24221c8468e689f91d1","value":"0xde0b6b3a7640000","input":"INPUT"}},{"id":1,"result":{"contractAddress":null,"logs":[]}}]""".Replace("INPUT", input)
        );

        (IReadOnlyList<TransferParty> parties, bool all, string? unread) = ChainReader.ParseEvmTransfer(answers)!.Value;

        parties.Should().HaveCount(2);
        all.Should().Be(complete);
        (unread is null).Should().Be(complete);
    }

    [Fact]
    public void EvmTransfer_WithMoreAddressesThanAreRead_SaysItIsNotComplete()
    {
        string logs = string.Join(
            ",",
            Enumerable.Range(1, ChainReader.MostParties + 5).Select(i =>
                $$"""{"topics":["0xddf252ad1be2c89b69c2b068fc378daa952ba7f163c4a11628f55a4df523b3ef","0x000000000000000000000000d47a1bdc6872ad2fd16e50149baa9924c653e624","0x{{i.ToString("x").PadLeft(64, '0')}}"]}"""
            )
        );
        JsonElement answers = Json(
            """[{"id":0,"result":{"from":"0xd47a1bdc6872ad2fd16e50149baa9924c653e624","to":"0xdac17f958d2ee523a2206206994597c13d831ec7"}},{"id":1,"result":{"contractAddress":null,"logs":[LOGS]}}]""".Replace("LOGS", logs)
        );

        (IReadOnlyList<TransferParty> parties, bool complete, _) = ChainReader.ParseEvmTransfer(answers)!.Value;

        parties.Should().HaveCount(ChainReader.MostParties);
        complete.Should().BeFalse();
    }

    [Fact]
    public void BitcoinTransfer_NamesWhereCoinsCameFromAndWentTo()
    {
        // 8425dc79…6660b7, a payment to an address OFAC lists; only the fields that are read are kept.
        JsonElement transaction = Json(
            """{"txid":"8425dc79625378ee7437b91771ad3aa237d6ccec566f8ad6c11121bee46660b7","vin":[{"txid":"334fb8249fc97f1563d476ebf5141d35d2d0c3dca88d31ceb00e7aeadf51cbea","prevout":{"scriptpubkey_address":"166HrcAqPtZuvLW22nVfCB4wauwWFgRDN1","value":4231192}}],"vout":[{"scriptpubkey_type":"p2pkh","scriptpubkey_address":"1JPfVv5cWRLx1js9NWxg46dG2CGbeRz4th","value":4195005},{"scriptpubkey_type":"op_return","value":0}],"status":{"confirmed":true}}"""
        );

        (IReadOnlyList<TransferParty> parties, bool complete, _) = ChainReader.ParseBitcoinTransfer(transaction);

        complete.Should().BeTrue();
        parties.Should().Equal(new TransferParty("166HrcAqPtZuvLW22nVfCB4wauwWFgRDN1", "Sender"), new TransferParty("1JPfVv5cWRLx1js9NWxg46dG2CGbeRz4th", "Recipient"));
    }

    [Fact]
    public void TronTransfer_ReadsTheRecipientOfATokenTransferOutOfTheCall()
    {
        // 24648f60…1d952b, a USDT transfer on Tron; signature and raw bytes left out.
        JsonElement transaction = Json(
            """{"raw_data":{"contract":[{"parameter":{"value":{"owner_address":"TKHuVq1oKVruCGLvqVexFs6dawKv6fQgFs","contract_address":"TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t","data":"a9059cbb000000000000000000000000e6425aee6f0266dd570bb4f1bc22e94fb121bd40000000000000000000000000000000000000000000000000000003a352944000"},"type_url":"type.googleapis.com/protocol.TriggerSmartContract"},"type":"TriggerSmartContract"}],"timestamp":1796744001037},"ret":[{"contractRet":"SUCCESS"}],"txID":"24648f60304b733f6fa449e9541f89bba641c121e18b0501224ef2afc81d952b"}"""
        );

        (IReadOnlyList<TransferParty> parties, bool complete, _) = ChainReader.ParseTronTransfer(transaction)!.Value;

        complete.Should().BeTrue();
        parties.Should().Equal(
            new TransferParty("TKHuVq1oKVruCGLvqVexFs6dawKv6fQgFs", "Sender"),
            new TransferParty("TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t", "Contract called"),
            // The network's own record of this transfer names this recipient.
            new TransferParty("TWxhucvVoGHk2JhaPhFWDit32QxW7DqN7r", "Token recipient")
        );
    }

    [Fact]
    public void TronTransfer_AnUnknownHashIsNotFound_AndAnyOtherContractCallIsNotComplete()
    {
        JsonElement other = Json(
            """{"raw_data":{"contract":[{"parameter":{"value":{"owner_address":"TKHuVq1oKVruCGLvqVexFs6dawKv6fQgFs","contract_address":"TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t","data":"095ea7b3000000000000000000000000e6425aee6f0266dd570bb4f1bc22e94fb121bd40"}},"type":"TriggerSmartContract"}]}}"""
        );

        ChainReader.ParseTronTransfer(Json("{}")).Should().BeNull();
        ChainReader.ParseTronTransfer(other)!.Value.Complete.Should().BeFalse();
    }

    [Theory]
    [InlineData("0x098B716B8Aaf21512996dC57EB0615e2383E2f96", "0x098b716b8aaf21512996dc57eb0615e2383e2f96")]
    // A Bitcoin address that starts with bc1 is one address in lower or upper case.
    [InlineData("BC1QAR0SRRR7XFKVY5L643LYDNW9RE59GTZZWF5MDQ", "bc1qar0srrr7xfkvy5l643lydnw9re59gtzzwf5mdq")]
    [InlineData(" bc1qar0srrr7xfkvy5l643lydnw9re59gtzzwf5mdq", "bc1qar0srrr7xfkvy5l643lydnw9re59gtzzwf5mdq")]
    // Two different Solana addresses that happen to start with bc1 stay two addresses.
    [InlineData("bc1AAAAAAAAAAAAAAAAAAAABBBBBBBBBBBBBBBBBBBB", "bc1AAAAAAAAAAAAAAAAAAAABBBBBBBBBBBBBBBBBBBB")]
    [InlineData("bc1aaaaaaaaaaaaaaaaaaaaBBBBBBBBBBBBBBBBBBBB", "bc1aaaaaaaaaaaaaaaaaaaaBBBBBBBBBBBBBBBBBBBB")]
    [InlineData("1JPfVv5cWRLx1js9NWxg46dG2CGbeRz4th", "1JPfVv5cWRLx1js9NWxg46dG2CGbeRz4th")]
    public void AnAddress_IsComparedInOneCaseOnlyWhereItsChainIgnoresCase(string address, string key)
    {
        SanctionedAddress.KeyOf(address).Should().Be(key);
    }

    [Theory]
    [InlineData("0x098B716B8Aaf21512996dC57EB0615e2383E2f96", ScreeningKind.Address, ScreeningNetwork.Evm)]
    [InlineData(" 0xCF51748C142beec1ef2c8f75f0e71898e4856703b6c76775d7910285694eca32 ", ScreeningKind.Transfer, ScreeningNetwork.Evm)]
    [InlineData("8425dc79625378ee7437b91771ad3aa237d6ccec566f8ad6c11121bee46660b7", ScreeningKind.Transfer, ScreeningNetwork.Bitcoin)]
    [InlineData("1JPfVv5cWRLx1js9NWxg46dG2CGbeRz4th", ScreeningKind.Address, ScreeningNetwork.Bitcoin)]
    [InlineData("bc1qxy2kgdygjrsqtzq2n0yrf2493p83kkfjhx0wlh", ScreeningKind.Address, ScreeningNetwork.Bitcoin)]
    [InlineData("TJCBpxZ3yC7C7oegSRZMFxBcscmUVeSA36", ScreeningKind.Address, ScreeningNetwork.Tron)]
    [InlineData("7xKXtg2CW87d97TXJSDpbD5jBkheTqA83TZRuJosgAsU", ScreeningKind.Address, ScreeningNetwork.Solana)]
    [InlineData("44dZUJ7w1T3fKAvFW8XyXUVoAGSbFvXef2wcbnsjNKGWYorpLJBjth5VKSFhLGkpYKJb2J341tdZHBnbpv72WL7e8zuxfbS", ScreeningKind.Address, ScreeningNetwork.Other)]
    public void Target_IsToldFromHowItIsWritten(string input, ScreeningKind kind, ScreeningNetwork network)
    {
        ScreeningTarget target = ScreeningTarget.Detect(input)!;

        target.Kind.Should().Be(kind);
        target.Network.Should().Be(network);
        target.Reference.Should().Be(kind == ScreeningKind.Transfer ? input.Trim().ToLowerInvariant() : input.Trim());
    }

    [Theory]
    [InlineData("")]
    [InlineData("hello")]
    [InlineData("0x098B716B8Aaf21512996dC57EB0615e2383E2f9")]
    [InlineData("an address with spaces in it, long enough")]
    public void Target_ThatIsNeitherAnAddressNorAHash_IsNotGuessed(string input)
    {
        ScreeningTarget.Detect(input).Should().BeNull();
    }
}
